// @vitest-environment jsdom
/** A write run in the SQL console left the data editor on the rows it had read before. */
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { EditorView } from '@codemirror/view';

const { notifyRowsChanged, execSqlScript } = vi.hoisted(() => ({ notifyRowsChanged: vi.fn(), execSqlScript: vi.fn() }));
vi.mock('@standardbeagle/edit-db', async (original) => ({ ...(await original<object>()), notifyRowsChanged }));
vi.mock('./lib/sql-bridge', () => ({ isSqlBridgeAvailable: () => true, execSqlScript }));
vi.mock('./lib/builder-bridge', () => ({ getBuilderSchema: () => Promise.reject(new Error('no schema in this test')) }));

import { SqlConsole } from './SqlConsole';

afterEach(() => { cleanup(); vi.clearAllMocks(); window.localStorage.clear(); });

async function runSql(sql: string, result: { columns: { name: string; type: string }[]; rows: unknown[][]; rowsAffected: number }) {
  execSqlScript.mockResolvedValue({ outcomes: [{ result: { truncated: false, ...result }, elapsedMs: 1 }], transaction: 'none' });
  render(<SqlConsole provider="sqlserver" />);
  EditorView.findFromDOM(document.querySelector('.cm-editor') as HTMLElement)!.dispatch({ changes: { from: 0, insert: sql } });
  fireEvent.click(screen.getByRole('button', { name: /^Run/ }));
  await waitFor(() => expect(screen.getByText(/Statement 1/)).toBeTruthy());
}

describe('SqlConsole and the data editor', () => {
  it('tells the data editor after a write', async () => {
    await runSql('UPDATE orders SET status = 1', { columns: [], rows: [], rowsAffected: 5 });
    expect(notifyRowsChanged).toHaveBeenCalledTimes(1);
  });

  it('says nothing after a read', async () => {
    await runSql('SELECT id FROM orders', { columns: [{ name: 'id', type: 'int' }], rows: [[1]], rowsAffected: -1 });
    expect(notifyRowsChanged).not.toHaveBeenCalled();
  });
});
