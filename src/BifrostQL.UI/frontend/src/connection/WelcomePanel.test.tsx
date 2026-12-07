// @vitest-environment jsdom
/**
 * Removing ONE recent connection must not wipe the rest. The delete button used
 * to persist the filtered remainder itself and then call the parent's
 * "clear all" callback, whose owner wrote an empty list over the top — so a
 * single click on any `×` destroyed every recent connection, in the UI and in
 * localStorage, unrecoverably. The panel now reports the single removal to its
 * owner and never writes storage itself.
 */

import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen } from '@testing-library/react';
import { WelcomePanel } from './WelcomePanel';
import { QUICKSTART_SCHEMAS } from './QuickStart';
import { loadRecentConnections, saveRecentConnections } from './recent-connections';
import type { ConnectionInfo } from './types';

// Every describe renders the panel; without a file-wide cleanup one test's
// cards stay in the DOM and the next test finds two "Get Started" buttons.
afterEach(() => cleanup());

const conn = (id: string, name: string): ConnectionInfo => ({
  id,
  name,
  connectionString: `Data Source=/tmp/${id}.db`,
  connectedAt: new Date().toISOString(),
  server: 'localhost',
  database: name,
  provider: 'sqlite',
});

describe('WelcomePanel recent connections', () => {
  beforeEach(() => {
    localStorage.clear();
    vi.stubGlobal('fetch', vi.fn(() => Promise.resolve({ ok: false } as Response)));
  });

  afterEach(() => {
    cleanup();
    vi.unstubAllGlobals();
    localStorage.clear();
  });

  it('reports a single removal to the owner without clearing the whole list', () => {
    const all = [conn('1', 'alpha'), conn('2', 'beta'), conn('3', 'gamma')];
    saveRecentConnections(all);

    const onRemoveRecentConnection = vi.fn();
    const onClearRecentConnections = vi.fn();

    render(
      <WelcomePanel
        onConnectClick={() => {}}
        onQuickStart={() => {}}
        recentConnections={all}
        onRemoveRecentConnection={onRemoveRecentConnection}
        onClearRecentConnections={onClearRecentConnections}
      />,
    );

    fireEvent.click(screen.getByLabelText('Remove beta'));

    // The owner is told exactly which entry went away...
    expect(onRemoveRecentConnection).toHaveBeenCalledExactlyOnceWith('2');
    // ...and the "clear all" path stays untouched, so the owner never
    // overwrites storage with an empty list.
    expect(onClearRecentConnections).not.toHaveBeenCalled();
    // The panel does not persist on its own; the other two survive.
    expect(loadRecentConnections().map((c) => c.id)).toEqual(['1', '2', '3']);
  });

  it('manages its own list when the owner supplies none', () => {
    saveRecentConnections([conn('1', 'alpha'), conn('2', 'beta')]);

    render(<WelcomePanel onConnectClick={() => {}} onQuickStart={() => {}} />);

    fireEvent.click(screen.getByLabelText('Remove alpha'));

    expect(screen.queryByLabelText('Remove alpha')).toBeNull();
    expect(loadRecentConnections().map((c) => c.id)).toEqual(['2']);
  });
});

describe('WelcomePanel Try It Now card', () => {
  beforeEach(() => vi.stubGlobal('fetch', vi.fn(() => Promise.resolve({ ok: false } as Response))));

  it('counts the Quick Start templates it promises from the template list', () => {
    render(<WelcomePanel onConnectClick={() => {}} onQuickStart={() => {}} />);

    const card = screen.getByTestId('try-it-card');
    // The line used to say "Choose from 5 example databases" beside a picker of 8.
    expect(card.textContent).toContain(`Choose from ${QUICKSTART_SCHEMAS.length} example databases`);
    expect(QUICKSTART_SCHEMAS.length).toBeGreaterThan(5);
  });
});

describe('WelcomePanel cards', () => {
  beforeEach(() => {
    vi.stubGlobal('fetch', vi.fn(() => Promise.resolve({ ok: false } as Response)));
  });

  it('each card is a level-2 heading and one short, described button', () => {
    // The cards were whole <button>s wrapping an h3 and paragraphs: a
    // ~200-character accessible name, headings hidden from the outline, and a
    // "Get Started" that only looked like a button.
    const onQuickStart = vi.fn();
    const onConnectClick = vi.fn();
    render(<WelcomePanel onQuickStart={onQuickStart} onConnectClick={onConnectClick} />);

    expect(screen.getByRole('heading', { level: 2, name: 'Try It Now' })).toBeTruthy();
    expect(screen.getByRole('heading', { level: 2, name: 'Connect to Database' })).toBeTruthy();

    const start = screen.getByRole('button', { name: 'Get Started' });
    expect(start.getAttribute('aria-describedby')).toBe('welcome-try-subtitle');
    const connect = screen.getByRole('button', { name: 'Connect' });
    expect(connect.getAttribute('aria-describedby')).toBe('welcome-connect-subtitle');
    expect(screen.queryByRole('button', { name: /Try It Now/ })).toBeNull();

    fireEvent.click(start);
    expect(onQuickStart).toHaveBeenCalledTimes(1);
    fireEvent.click(connect);
    expect(onConnectClick).toHaveBeenCalledTimes(1);
    // A click elsewhere on the card still activates it.
    fireEvent.click(screen.getByText('SQL Server, PostgreSQL, MySQL, or SQLite'));
    expect(onConnectClick).toHaveBeenCalledTimes(2);
  });
});
