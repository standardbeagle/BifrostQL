// @vitest-environment jsdom
/**
 * UI-034 / UI-036 / UI-037, the SQL console:
 *  - executed statements were recorded to history with no way to get them back;
 *  - token colours were CodeMirror's light-page defaults on the dark editor
 *    (keywords 1.49:1), and the editor had no accessible name;
 *  - a capped result said only "(truncated)".
 */
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { EditorView } from '@codemirror/view';
import { tags } from '@lezer/highlight';

vi.mock('./lib/sql-bridge', () => ({
  isSqlBridgeAvailable: () => true,
  execSql: vi.fn(),
}));
vi.mock('./lib/builder-bridge', () => ({
  getBuilderSchema: () => Promise.reject(new Error('no schema in this test')),
}));

import { SqlConsole, sqlHighlightStyle, summarize } from './SqlConsole';
import { SQL_HISTORY_KEY } from './lib/sql-history';
import appCss from './app.css?raw';

afterEach(() => {
  cleanup();
  window.localStorage.clear();
});

const editorView = () => EditorView.findFromDOM(document.querySelector('.cm-editor') as HTMLElement)!;

function seedHistory(...statements: string[]) {
  window.localStorage.setItem(SQL_HISTORY_KEY, JSON.stringify(statements.map((sql, i) => ({ sql, executedAt: 1000 - i }))));
}

describe('SqlConsole', () => {
  // R2-23 sibling: Run was disabled on an empty buffer with no word on why.
  it('says what to type when Run is pressed on an empty buffer', async () => {
    render(<SqlConsole />);
    const run = screen.getByRole('button', { name: /^Run/ });
    expect((run as HTMLButtonElement).disabled).toBe(false);
    fireEvent.click(run);
    await waitFor(() => expect(screen.getByRole('status').textContent).toBe('Type a SQL statement to run, then press Run or Ctrl+Enter.'));
  });

  it('puts a statement from History back in the editor', async () => {
    seedHistory('SELECT 2 FROM orders', 'SELECT 1');
    render(<SqlConsole provider="postgres" />);

    const picker = screen.getByRole('combobox', { name: /previous statement/i });
    fireEvent.change(picker, { target: { value: '1' } });

    await waitFor(() => expect(editorView().state.doc.toString()).toBe('SELECT 1'));
  });

  it('colours SQL keywords with the dark-editor style', async () => {
    seedHistory('SELECT 1');
    render(<SqlConsole provider="postgres" />);
    fireEvent.change(screen.getByRole('combobox', { name: /previous statement/i }), { target: { value: '0' } });

    const keywordClass = sqlHighlightStyle.style([tags.keyword])!;
    expect(keywordClass).toBeTruthy();
    await waitFor(() => {
      const keyword = [...document.querySelectorAll('.cm-content span')].find((span) => span.textContent === 'SELECT');
      expect(keyword?.className.split(/\s+/)).toContain(keywordClass);
    });
  });

  it('names the editor for assistive technology', () => {
    render(<SqlConsole provider="sqlite" />);
    expect(document.querySelector('.cm-content')?.getAttribute('aria-label')).toBe('SQL editor');
  });
});

/** WCAG relative luminance contrast of a #rrggbb colour against another. */
function contrast(a: string, b: string): number {
  const lum = (hex: string) => {
    const [r, g, bl] = [1, 3, 5].map((i) => parseInt(hex.slice(i, i + 2), 16) / 255)
      .map((c) => (c <= 0.03928 ? c / 12.92 : ((c + 0.055) / 1.055) ** 2.4));
    return 0.2126 * r + 0.7152 * g + 0.0722 * bl;
  };
  const [hi, lo] = [lum(a), lum(b)].sort((x, y) => y - x);
  return (hi + 0.05) / (lo + 0.05);
}

describe('sqlHighlightStyle', () => {
  it('keeps every token colour at 4.5:1 or better on the editor surface', () => {
    // The rules are read back from the style module CodeMirror mounts.
    // Each names a palette token; its value comes from app.css.
    const token = (name: string) => new RegExp(`${name}:\\s*(#[0-9a-f]{6})`, 'i').exec(appCss)?.[1];
    const css = sqlHighlightStyle.module?.getRules() ?? '';
    const names = [...css.matchAll(/color:\s*var\((--[\w-]+)\)/g)].map((m) => m[1]);
    expect(names.length).toBeGreaterThanOrEqual(5);
    const surface = token('--void-surface')!;
    expect(surface).toMatch(/^#/);
    for (const name of names) {
      const colour = token(name);
      expect(colour, name).toMatch(/^#/);
      expect(contrast(colour!, surface), name).toBeGreaterThanOrEqual(4.5);
    }
  });
});

// R2-08: the console showed only the driver's text ("SQLite Error 8: 'attempt
// to write a readonly database'"), with no plain sentence to lead it.
describe('SqlConsole errors', () => {
  it('leads the database text with the plain sentence the host sends', async () => {
    const { execSql } = await import('./lib/sql-bridge');
    const { BridgeError } = await import('./lib/native-bridge');
    vi.mocked(execSql).mockRejectedValue(new BridgeError('error', "SQLite Error 8: 'attempt to write a readonly database'.",
      undefined, 'This database is open read-only, so it cannot be changed.'));
    render(<SqlConsole provider="sqlite" />);
    editorView().dispatch({ changes: { from: 0, insert: "UPDATE posts SET title = 'x'" } });
    fireEvent.click(await screen.findByRole('button', { name: /^Run/ }));

    const alert = await screen.findByRole('alert');
    const lead = alert.querySelector('.sql-console__error-summary');
    expect(lead?.textContent).toBe('This database is open read-only, so it cannot be changed.');
    expect(alert.textContent).toContain("SQLite Error 8: 'attempt to write a readonly database'.");
    expect(alert.firstElementChild).toBe(lead);
  });
});

describe('summarize', () => {
  // H-45: CREATE TABLE read "-1 row(s) affected" on SQL Server and Postgres.
  it('says a statement with no row count completed, not -1 rows', () => {
    expect(summarize({ columns: [], rows: [], rowsAffected: -1, truncated: false } as never)).toBe('Statement completed');
    // Control: a counted write keeps its count, zero included.
    expect(summarize({ columns: [], rows: [], rowsAffected: 2, truncated: false } as never)).toBe('2 row(s) affected');
    expect(summarize({ columns: [], rows: [], rowsAffected: 0, truncated: false } as never)).toBe('0 row(s) affected');
  });
  it('says a capped result shows only its first rows and how to narrow it', () => {
    const text = summarize({ columns: [{ name: 'id', type: 'int' }], rows: Array.from({ length: 1000 }, (_, i) => [i]), rowsAffected: -1, truncated: true } as never);
    expect(text).toMatch(/^1000 row\(s\): the first 1000 only, the result has more/);
    expect(text).toMatch(/WHERE or LIMIT/);
  });
});
