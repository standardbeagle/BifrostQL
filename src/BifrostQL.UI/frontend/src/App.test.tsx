// @vitest-environment jsdom
/**
 * `loadSession()` sat in App's render body, so every single render re-ran its
 * read-parse-sanitize-**write** cycle against sessionStorage and produced a
 * fresh `restored` object identity — fed into useConnectionFlows, where it is
 * only ever meaningful on mount. A lazy state initializer runs it exactly once.
 */

import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { act, cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import type { ConnectionInfo } from './connection/types';

const session = vi.hoisted(() => ({
  loadSession: vi.fn<() => ConnectionInfo | null>(() => null),
  saveSession: vi.fn(),
}));
// Every `uiPath` an editor mount was given, in mount order.
const editorMounts = vi.hoisted(() => ({ uiPaths: [] as Array<string | undefined>, navigate: null as ((location: string) => void) | null }));
vi.mock('./connection/session', () => session);


// The real editor is expensive to mount, but its ONE behaviour that matters
// here is the schema query: `useSchema` runs on a per-mount QueryClient with
// `staleTime: Infinity`, so it fires exactly once per mount, through whatever
// fetcher the shell handed that mount. The stub reproduces that — a
// mount-only query — so a mount carrying the previous profile's transport
// shows up as a request to the previous profile's URL. Everything else the
// app imports from the package is kept real.
vi.mock('@standardbeagle/edit-db', async (importOriginal) => {
  const React = await import('react');
  const { useNavigate } = await import('@standardbeagle/virtual-router');
  return {
    ...(await importOriginal<Record<string, unknown>>()),
    default: ({ fetcher, uiPath }: { fetcher?: { query: (q: string) => Promise<unknown> }; uiPath?: string }) => {
      editorMounts.navigate = useNavigate();
      React.useEffect(() => {
        editorMounts.uiPaths.push(uiPath);
        void fetcher?.query('{ _dbSchema { dbName } }').catch(() => undefined);
        // Mount-only, matching the editor's per-mount schema query.
        // eslint-disable-next-line react-hooks/exhaustive-deps
      }, []);
      return null;
    },
  };
});

// Statically imported: pulling App (and the edit-db bundle behind it) in from
// inside the test body counts its load time against the per-test timeout.
import App from './App';
import { PROFILE_STORAGE_KEY } from './profiles/api-profiles';
import { SCHEMA_RELOADED_EVENT } from './lib/schema-reload';

const CONNECTED: ConnectionInfo = {
  id: 'conn-1',
  name: 'Test connection',
  connectionString: '',
  connectedAt: '2026-01-01T00:00:00.000Z',
  server: 'localhost',
  database: 'testdb',
  provider: 'sqlserver',
};

// Two profiles with DIFFERENT endpoints: a single-profile fixture cannot
// distinguish "queried the new profile" from "queried anything at all".
const PROFILES = [
  { id: 'default', label: 'Database (raw)', serverProfile: null },
  { id: 'reporting', label: 'Reporting', serverProfile: 'reporting' },
];

const rawGraphqlUrl = () => `${window.location.origin}/graphql`;

/**
 * Installs a fetch stub that answers the profile list and any GraphQL POST,
 * and returns the list of GraphQL URLs requested, in order.
 */
function installFetch(data: unknown = {}): string[] {
  const graphqlUrls: string[] = [];
  vi.stubGlobal('fetch', vi.fn((input: RequestInfo | URL) => {
    const url = String(input);
    if (url.includes('/api/profiles')) {
      return Promise.resolve({ ok: true, status: 200, json: () => Promise.resolve(PROFILES) } as Response);
    }
    if (url.includes('/graphql')) {
      graphqlUrls.push(url);
      return Promise.resolve({ ok: true, status: 200, json: () => Promise.resolve({ data }) } as Response);
    }
    return Promise.resolve({ ok: false, status: 404, json: () => Promise.resolve({}) } as Response);
  }));
  return graphqlUrls;
}

beforeEach(() => {
  editorMounts.uiPaths.length = 0;
  editorMounts.navigate = null;
  window.history.replaceState(null, '', '/');
  session.loadSession.mockClear();
  session.loadSession.mockReturnValue(null);
  window.localStorage.clear();
  vi.stubGlobal('fetch', vi.fn(() => Promise.resolve({ ok: false, json: () => Promise.resolve({}) } as Response)));
});

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  window.localStorage.clear();
});

describe('App session restore', () => {
  it('reads the stored session once, not on every render', () => {
    render(<App />);

    const afterMount = session.loadSession.mock.calls.length;
    expect(afterMount).toBe(1);

    // Any state change re-renders App; the session must not be re-read.
    fireEvent.click(screen.getByTestId('connect-card'));

    expect(session.loadSession.mock.calls.length).toBe(afterMount);
  });
});

/**
 * The editor's route was seeded with a literal '/', so a window opened on a
 * table's URL (a deep link, or a reload after a move in the editor had written the route
 * to the address bar) landed on the start page of the restored session instead.
 * The control pins the start page for a bare origin, so the deep-link fact
 * cannot pass by the editor receiving the same path either way.
 */
describe('App deep links', () => {
  it('opens the restored session on the table route in the address bar', async () => {
    window.history.replaceState(null, '', '/tblItem?cf=abc');
    session.loadSession.mockReturnValue(CONNECTED);
    installFetch();

    render(<App />);

    await waitFor(() => expect(editorMounts.uiPaths.length).toBeGreaterThan(0));
    expect(editorMounts.uiPaths[0]).toBe('/tblItem?cf=abc');
  });

  // ad4673c8's sibling: a remount (here a profile switch; also a pane switch
  // or a transport toggle) re-seeds the editor from the shell's route, which
  // must be where the user navigated, not the window's first URL.
  it('remounts the editor on the route the user navigated to', async () => {
    window.history.replaceState(null, '', '/tblItem');
    session.loadSession.mockReturnValue(CONNECTED);
    installFetch();

    render(<App />);
    await screen.findByRole('option', { name: 'Reporting' });
    await waitFor(() => expect(editorMounts.navigate).not.toBeNull());
    act(() => editorMounts.navigate!('/tblStock?cf=xyz'));
    const before = editorMounts.uiPaths.length;

    fireEvent.change(screen.getByLabelText('Profile'), { target: { value: 'reporting' } });

    await waitFor(() => expect(editorMounts.uiPaths.length).toBeGreaterThan(before));
    expect(editorMounts.uiPaths[editorMounts.uiPaths.length - 1]).toBe('/tblStock?cf=xyz');
    expect(window.location.pathname + window.location.search).toBe('/tblStock?cf=xyz');
  });

  it('opens on the start page when the address bar names no route', async () => {
    session.loadSession.mockReturnValue(CONNECTED);
    installFetch();

    render(<App />);

    await waitFor(() => expect(editorMounts.uiPaths.length).toBeGreaterThan(0));
    expect(editorMounts.uiPaths[0]).toBe('/');
  });
});

/**
 * H13. The shell changes `graphqlPath` and remounts the editor in one batch,
 * but the transport behind the fetcher is rebuilt in an effect that runs
 * afterwards. The remounted editor therefore issued its once-per-mount schema
 * query over the PREVIOUS profile's transport and cached that answer forever
 * (staleTime Infinity), while later table queries went to the new profile —
 * profile A's schema over profile B's data.
 *
 * The negative assertion is the load-bearing half: a test that only checks
 * that the new URL is eventually hit passes on the buggy code, which hits the
 * old URL first and the new one later.
 */
describe('App profile switching', () => {
  it('sends the schema query only to the newly selected profile', async () => {
    session.loadSession.mockReturnValue(CONNECTED);
    const graphqlUrls = installFetch();

    render(<App />);

    // Wait for the two-profile list to land: the picker is disabled while the
    // app still holds the single-entry fallback.
    await screen.findByRole('option', { name: 'Reporting' });
    await waitFor(() => expect(graphqlUrls.length).toBeGreaterThan(0));
    const beforeSwitch = graphqlUrls.length;
    expect(graphqlUrls[0]).toBe(rawGraphqlUrl());

    fireEvent.change(screen.getByLabelText('Profile'), { target: { value: 'reporting' } });

    await waitFor(() => expect(graphqlUrls.length).toBeGreaterThan(beforeSwitch));
    const afterSwitch = graphqlUrls.slice(beforeSwitch);
    expect(afterSwitch).not.toContain(rawGraphqlUrl());
    expect(afterSwitch.every((url) => url.includes('profile=reporting'))).toBe(true);
  });

  it('sends the FIRST schema query to a persisted non-default profile', async () => {
    // Same race at startup: the persisted id is not resolvable until the
    // profile list arrives, so the editor used to mount on the raw default and
    // cache its schema before the real profile was known.
    window.localStorage.setItem(PROFILE_STORAGE_KEY, 'reporting');
    session.loadSession.mockReturnValue(CONNECTED);
    const graphqlUrls = installFetch();

    render(<App />);

    await waitFor(() => expect(graphqlUrls.length).toBeGreaterThan(0));
    expect(graphqlUrls[0]).toContain('profile=reporting');
    expect(graphqlUrls).not.toContain(rawGraphqlUrl());
  });
});

/**
 * UI-033/034: the shell rendered only the active pane, so every pane switch
 * unmounted the others: the SQL console's text and results, the builder's
 * design, a chart being edited, and the grid itself (remounted on return).
 * Panes now stay mounted once shown (PaneDeck).
 */
describe('App pane switching', () => {
  it('keeps a pane\'s work and does not remount the grid across a switch', async () => {
    session.loadSession.mockReturnValue(CONNECTED);
    installFetch();
    render(<App />);
    await waitFor(() => expect(editorMounts.uiPaths.length).toBe(1));

    fireEvent.click(screen.getByRole('button', { name: 'Charts' }));
    fireEvent.change(await screen.findByLabelText('Chart name'), { target: { value: 'Orders by status' } });
    fireEvent.click(screen.getByRole('button', { name: 'Pivot' }));
    fireEvent.click(screen.getByRole('button', { name: 'Charts' }));

    expect(screen.getByLabelText<HTMLInputElement>('Chart name').value).toBe('Orders by status');

    fireEvent.click(screen.getByRole('button', { name: 'Data' }));
    await act(async () => { await Promise.resolve(); });
    expect(editorMounts.uiPaths.length).toBe(1);
  });
});

// WCAG 2.4.2: the window title named the app only ("BifrostQL - Database
// Explorer") on every screen, table and pane.
describe('App window title', () => {
  it('follows the open table and the editor pane', async () => {
    window.history.replaceState(null, '', '/order_lines');
    session.loadSession.mockReturnValue(CONNECTED);
    installFetch();

    render(<App />);
    await waitFor(() => expect(document.title).toBe('Order Lines · Test connection · BifrostQL'));

    await waitFor(() => expect(editorMounts.navigate).not.toBeNull());
    act(() => editorMounts.navigate!('/customers'));
    await waitFor(() => expect(document.title).toBe('Customers · Test connection · BifrostQL'));

    fireEvent.click(screen.getByRole('button', { name: 'Reports' }));
    await waitFor(() => expect(document.title).toBe('Reports · Test connection · BifrostQL'));
  });

  it("names the table by its title", async () => {
    window.history.replaceState(null, '', '/wp_posts');
    session.loadSession.mockReturnValue(CONNECTED);
    installFetch({ _dbSchema: [{ schema: 'blog', dbName: 'wp_posts', graphQlName: 'wp_posts', metadata: [{ key: 'title', value: 'Posts' }] }] });

    render(<App />);
    await waitFor(() => expect(document.title).toBe('Posts · Test connection · BifrostQL'));
  });

  it('is the base title on the start page', () => {
    render(<App />);
    expect(document.title).toBe('BifrostQL - Database Explorer');
  });
});

// The theme could only be chosen in the editor header; every screen before it
// carries the same switch (G-06 follow-up).
describe('App theme switch before connecting', () => {
  const themeSwitch = () => screen.getByRole('radiogroup', { name: 'Colour theme' });

  it('is on the welcome, Quick Start, provider and connection screens', async () => {
    render(<App />);
    expect(themeSwitch()).toBeTruthy();
    fireEvent.click(screen.getByTestId('try-it-card'));
    await waitFor(() => expect(screen.getAllByRole('button', { name: /launch|create|start/i }).length).toBeGreaterThan(0));
    expect(themeSwitch()).toBeTruthy();
    fireEvent.click(screen.getAllByRole('button', { name: /Back/ })[0]);
    fireEvent.click(screen.getByRole('button', { name: 'Connect' }));
    await screen.findByRole('heading', { name: 'Select Database Provider' });
    expect(themeSwitch()).toBeTruthy();
    fireEvent.click(screen.getAllByRole('button', { name: /PostgreSQL/ })[0]);
    await screen.findByRole('form');
    expect(themeSwitch()).toBeTruthy();
  });
});

// UI-064: no <main> on the start, connection and builder screens (axe
// landmark-one-main on 15 screens), and the dashboards pane nested its own
// main/aside. The shell gives every screen exactly one main, except the data
// editor, whose main is edit-db's.
describe('App landmarks', () => {
  it('the start page has one main landmark', () => {
    render(<App />);
    expect(screen.getAllByRole('main')).toHaveLength(1);
  });

  it('every editor pane but the data editor sits in one shell main, and the header is a banner', async () => {
    session.loadSession.mockReturnValue(CONNECTED);
    installFetch();
    render(<App />);
    await waitFor(() => expect(editorMounts.uiPaths.length).toBeGreaterThan(0));
    expect(screen.getByRole('banner')).toBeTruthy();
    // The (mocked) data editor brings its own main; the shell adds none.
    expect(screen.queryAllByRole('main')).toHaveLength(0);
    for (const pane of ['Reports', 'Dashboards'] as const) {
      fireEvent.click(screen.getByRole('button', { name: pane }));
      await waitFor(() => expect(screen.getAllByRole('main')).toHaveLength(1));
      expect(screen.queryAllByRole('complementary')).toHaveLength(0);
    }
  });

  // R2-21: the skip link's href was "#main", which named no element, so axe
  // did not take it for a skip link and reported it as content outside every
  // landmark on each editor screen. Its href names the visible pane's main.
  it('the skip link names the visible pane\'s main by id and focuses it', async () => {
    session.loadSession.mockReturnValue(CONNECTED);
    installFetch();
    render(<App />);
    await waitFor(() => expect(editorMounts.uiPaths.length).toBeGreaterThan(0));
    // The data editor's main is edit-db's own.
    expect(screen.getByRole('link', { name: 'Skip to table data' }).getAttribute('href')).toBe('#edit-db-main');
    for (const pane of ['Reports', 'Dashboards'] as const) {
      fireEvent.click(screen.getByRole('button', { name: pane }));
      const main = await screen.findByRole('main');
      const skip = screen.getByRole('link', { name: 'Skip to main content' });
      const id = skip.getAttribute('href')!.replace(/^#/, '');
      expect(document.getElementById(id)).toBe(main);
      fireEvent.click(skip);
      expect(document.activeElement).toBe(main);
    }
  });
});

// R1-19: Retry on a failed saved-server connect cleared the message while it
// ran, which unmounted the banner and the focused Retry button: when the retry
// failed again, focus was on <body>. Dismiss dropped focus the same way.
describe('App connect error banner focus', () => {
  function installVault(): { release: () => void } {
    let release: () => void = () => undefined;
    vi.stubGlobal('fetch', vi.fn((input: RequestInfo | URL) => {
      const url = String(input);
      if (url.includes('/api/vault/servers')) {
        return Promise.resolve({ ok: true, status: 200, json: () => Promise.resolve([{ name: 'offline', provider: 'postgres', host: 'h', port: 1, tags: [], hasSsh: false, hasPassword: true }]) } as Response);
      }
      if (url.includes('/api/vault/connect')) {
        return new Promise<Response>((resolve) => {
          release = () => resolve({ ok: true, status: 200, json: () => Promise.resolve({ success: false, error: 'Cannot reach the database server.' }) } as Response);
        });
      }
      return Promise.resolve({ ok: false, status: 404, json: () => Promise.resolve({}) } as Response);
    }));
    return { release: () => release() };
  }

  it('keeps focus on Retry while it runs and after it fails again', async () => {
    const vault = installVault();
    render(<App />);
    fireEvent.click(await screen.findByRole('button', { name: 'Connect to offline' }));
    await act(async () => { vault.release(); });
    const retry = await screen.findByRole('button', { name: 'Retry' });

    retry.focus();
    fireEvent.click(retry);
    expect(await screen.findByRole('button', { name: 'Retrying…' })).toBe(retry);
    expect(document.activeElement).toBe(retry);

    await act(async () => { vault.release(); });
    expect(await screen.findByRole('button', { name: 'Retry' })).toBe(retry);
    expect(document.activeElement).toBe(retry);
    expect(document.querySelector('.bifrost-error-banner [role="status"]')?.textContent).toBe('Retry failed.');
  });

  it('Dismiss moves focus to the screen, not <body>', async () => {
    const vault = installVault();
    render(<App />);
    fireEvent.click(await screen.findByRole('button', { name: 'Connect to offline' }));
    await act(async () => { vault.release(); });
    const dismiss = await screen.findByRole('button', { name: 'Dismiss error' });
    dismiss.focus();
    fireEvent.click(dismiss);
    await waitFor(() => expect(screen.queryByRole('alert')).toBeNull());
    expect(document.activeElement?.tagName).toBe('MAIN');
  });
});

/**
 * A-08 (regresses H-53): after a schema reload, the Data editor remounted but
 * every other pane already shown kept the tables it read when first visited,
 * until a browser refresh. The panes read `_dbSchema` in an effect keyed on
 * their fetcher; the shell hands them a new one per reload, so each re-reads
 * without a remount (a chart's unsaved name survives), on every reload.
 */
describe('App panes after a schema reload', () => {
  it('every pane already shown reads the schema again, twice over, and keeps its draft', async () => {
    session.loadSession.mockReturnValue(CONNECTED);
    // The ER diagram's canvas (@xyflow) measures itself; jsdom has no ResizeObserver.
    vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });
    let tables = [{ schema: 'main', dbName: 'orders', graphQlName: 'orders', columns: [] as unknown[] }];
    const schemaReads: string[] = [];
    vi.stubGlobal('fetch', vi.fn((input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      if (url.includes('/api/profiles')) {
        return Promise.resolve({ ok: true, status: 200, json: () => Promise.resolve(PROFILES) } as Response);
      }
      if (url.includes('/graphql')) {
        const query = String((JSON.parse(String(init?.body ?? '{}')) as { query?: string }).query ?? '');
        const name = /query\s+(\w+)/.exec(query)?.[1];
        if (query.includes('_dbSchema') && name) schemaReads.push(name);
        return Promise.resolve({ ok: true, status: 200, json: () => Promise.resolve({ data: query.includes('_dbSchema') ? { _dbSchema: tables } : {} }) } as Response);
      }
      return Promise.resolve({ ok: false, status: 404, json: () => Promise.resolve({}) } as Response);
    }));
    render(<App />);
    await waitFor(() => expect(editorMounts.uiPaths.length).toBe(1));

    for (const pane of ['Charts', 'Pivot', 'ER diagram', 'Reports', 'Dashboards']) {
      fireEvent.click(screen.getByRole('button', { name: pane }));
    }
    fireEvent.click(screen.getByRole('button', { name: 'Charts' }));
    fireEvent.change(await screen.findByLabelText('Chart name'), { target: { value: 'Orders by status' } });
    const chartTables = () => [...screen.getByLabelText<HTMLSelectElement>('Chart table').options].map((option) => option.value);
    await waitFor(() => expect(chartTables()).toEqual(['', 'orders']));
    const counts = () => ({
      charts: schemaReads.filter((name) => name === 'PaneSchema').length,
      erd: schemaReads.filter((name) => name === 'ErdSchema').length,
    });
    await waitFor(() => expect(counts().erd).toBe(1));
    const first = counts();
    // Charts, Pivot, Reports and Dashboards each read the pane schema once.
    expect(first.charts).toBe(4);

    for (const [round, table] of [[1, 'qa_keys'], [2, 'qa_second']] as const) {
      tables = [...tables, { schema: 'main', dbName: table, graphQlName: table, columns: [] }];
      act(() => { window.dispatchEvent(new CustomEvent(SCHEMA_RELOADED_EVENT, { detail: { tables: tables.length } })); });
      await waitFor(() => expect(counts()).toEqual({ charts: first.charts * (round + 1), erd: round + 1 }));
      await waitFor(() => expect(chartTables()).toEqual(['', ...tables.map((t) => t.graphQlName)]));
    }

    // Re-read in place, not remounted: the unsaved chart name is still there.
    expect(screen.getByLabelText<HTMLInputElement>('Chart name').value).toBe('Orders by status');
  });
});
