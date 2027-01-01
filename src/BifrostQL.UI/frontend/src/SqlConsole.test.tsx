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
  execSqlScript: vi.fn(),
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
    const { execSqlScript } = await import('./lib/sql-bridge');
    vi.mocked(execSqlScript).mockResolvedValue({
      outcomes: [{
        error: { message: "SQLite Error 8: 'attempt to write a readonly database'.", summary: 'This database is open read-only, so it cannot be changed.' },
        elapsedMs: 1,
      }],
      transaction: 'none',
    });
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
    expect(summarize({ columns: [], rows: [], rowsAffected: 2, truncated: false } as never)).toBe('2 rows affected');
    expect(summarize({ columns: [], rows: [], rowsAffected: 0, truncated: false } as never)).toBe('0 rows affected');
  });
  it('says a capped result shows only its first rows and how to narrow it', () => {
    const text = summarize({ columns: [{ name: 'id', type: 'int' }], rows: Array.from({ length: 1000 }, (_, i) => [i]), rowsAffected: -1, truncated: true } as never);
    expect(text).toMatch(/^1,000 rows: the first 1,000 only, the result has more/);
    expect(text).toMatch(/WHERE or LIMIT/);
  });
});

// A-24: a one-row result read "1 row(s)", and so did a one-row write.
describe('summarize counts', () => {
  const query = (n: number) => ({ columns: [{ name: 'value', type: 'int' }], rows: Array.from({ length: n }, (_, i) => [i]), rowsAffected: -1, truncated: false }) as never;
  it('says 1 row, and rows for any other count', () => {
    expect(summarize(query(1))).toBe('1 row');
    expect(summarize(query(2))).toBe('2 rows');
    expect(summarize(query(0))).toBe('0 rows');
    expect(summarize({ columns: [], rows: [], rowsAffected: 1, truncated: false } as never)).toBe('1 row affected');
    expect(summarize({ ...(query(1) as object), truncated: true } as never)).toMatch(/^1 row: the first 1 only/);
  });
});

// A-21: History options cut at 79 characters, so statements that differ only at
// the end (a column alias) read the same.
describe('SqlConsole history labels', () => {
  it('keeps the end of a long statement visible in its option', () => {
    const long = (tail: string) => `select 1 as ${'test_'.repeat(20)}${tail}`;
    seedHistory(long('d'), long('c'));
    render(<SqlConsole provider="sqlite" />);
    const options = Array.from(screen.getByRole('combobox', { name: /previous statement/i }).querySelectorAll('option')).slice(1);
    const texts = options.map((o) => o.textContent ?? '');
    expect(new Set(texts).size).toBe(2);
    expect(texts[0]).toMatch(/^select 1 as test_.*….*test_d$/);
    expect(texts[1]).toMatch(/test_c$/);
    for (const text of texts) expect(text.length).toBeLessThanOrEqual(80);
    expect(options[0].getAttribute('title')).toBe(long('d'));
  });
});

// A-18 and A-24 in the console: two result blocks, each export button named by
// its statement, each heading counting "1 row".
describe('SqlConsole result blocks', () => {
  it('names each block\'s export buttons by statement and counts one row as 1 row', async () => {
    const { execSqlScript } = await import('./lib/sql-bridge');
    vi.mocked(execSqlScript).mockImplementation(async (statements: string[]) => ({
      outcomes: statements.map((sql) => ({
        result: { columns: [{ name: sql.includes('2') ? 'b' : 'a', type: 'int' }], rows: [[1]], rowsAffected: -1, truncated: false },
        elapsedMs: 1,
      })),
      transaction: 'none',
    }));
    render(<SqlConsole provider="postgres" />);
    editorView().dispatch({ changes: { from: 0, insert: 'select 1 as a; select 2 as b;' } });
    fireEvent.click(await screen.findByRole('button', { name: /^Run/ }));

    expect(await screen.findByRole('button', { name: 'Export CSV, Statement 1' })).toBeTruthy();
    expect(screen.getByRole('button', { name: 'Export CSV, Statement 2' })).toBeTruthy();
    expect(screen.getByRole('button', { name: 'Export JSON, Statement 2' })).toBeTruthy();
    expect(screen.getByRole('region', { name: 'Statement 2 results, 1 row' })).toBeTruthy();
    const heads = Array.from(document.querySelectorAll('.sql-console__statement-head')).map((h) => h.textContent ?? '');
    expect(heads).toHaveLength(2);
    for (const head of heads) expect(head).toMatch(/· 1 row ·/);
  });
});

// One Run is one session: a transaction the script leaves open is rolled back by the host, and
// the console says so. Silence would read as "saved".
describe('SqlConsole transactions', () => {
  const done = { result: { columns: [], rows: [], rowsAffected: 1, truncated: false }, elapsedMs: 1 };
  async function run(sql: string, answer: Awaited<ReturnType<typeof import('./lib/sql-bridge')['execSqlScript']>> | Error) {
    const { execSqlScript } = await import('./lib/sql-bridge');
    vi.mocked(execSqlScript).mockReset();
    if (answer instanceof Error) vi.mocked(execSqlScript).mockRejectedValue(answer);
    else vi.mocked(execSqlScript).mockResolvedValue(answer);
    render(<SqlConsole provider="sqlite" />);
    editorView().dispatch({ changes: { from: 0, insert: sql } });
    fireEvent.click(await screen.findByRole('button', { name: /^Run/ }));
    return vi.mocked(execSqlScript);
  }

  it('sends the whole script in one call and says when its transaction was rolled back', async () => {
    const exec = await run('BEGIN; UPDATE t SET x = 1;', { outcomes: [done, done], transaction: 'rolledBack' });
    expect((await screen.findByRole('alert')).textContent)
      .toBe('The transaction was not committed when the run ended, so it was rolled back. None of its changes were saved.');
    expect(exec.mock.calls).toEqual([[['BEGIN', 'UPDATE t SET x = 1']]]);
  });

  it('says so when the connection was lost before the host could ask', async () => {
    await run('BEGIN; UPDATE t SET x = 1;', { outcomes: [done, { error: { message: 'gone' }, elapsedMs: 1 }], transaction: 'unknown' });
    await screen.findByText(/^The app could not check for an open transaction when the run ended\. If there was one, the database rolls it back\.$/);
  });

  it('says nothing about a transaction when none was left open', async () => {
    await run('UPDATE t SET x = 1;', { outcomes: [done], transaction: 'none' });
    await screen.findByText(/1 row affected/);
    expect(screen.queryByRole('alert')).toBeNull();
  });

  it('says what a timed-out run kept, and offers its statements back', async () => {
    const { BridgeError } = await import('./lib/native-bridge');
    await run('UPDATE t SET x = 1;', new BridgeError('timeout', 'timed out after 60000ms'));
    expect((await screen.findByRole('alert')).textContent).toMatch(/^The run took too long and was stopped\..*\ntimed out after 60000ms$/);
    expect(screen.getByRole('option', { name: 'UPDATE t SET x = 1' })).toBeTruthy();
  });
});
