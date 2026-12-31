// @vitest-environment jsdom
/**
 * H-53: a table made in the SQL pane stayed invisible to every other pane until a reconnect.
 * The host read the schema once per connect, and nothing offered to read it again.
 */
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { EditorView } from '@codemirror/view';

const bridge = vi.hoisted(() => ({ send: vi.fn() }));
vi.mock('./lib/native-bridge', async (importOriginal) => ({
  ...(await importOriginal<typeof import('./lib/native-bridge')>()),
  sendBridgeRequest: bridge.send,
  isAnyBridgeAvailable: () => true,
}));
vi.mock('./lib/sql-bridge', () => ({
  isSqlBridgeAvailable: () => true,
  execSqlScript: vi.fn(),
}));
const builder = vi.hoisted(() => ({ getBuilderSchema: vi.fn() }));
vi.mock('./lib/builder-bridge', () => builder);

import { SqlConsole } from './SqlConsole';
import { SCHEMA_RELOADED_EVENT, isSchemaChangingStatement } from './lib/schema-reload';

afterEach(() => {
  cleanup();
  vi.clearAllMocks();
  window.localStorage.clear();
});

const editorView = () => EditorView.findFromDOM(document.querySelector('.cm-editor') as HTMLElement)!;

async function run(sql: string) {
  const { execSqlScript } = await import('./lib/sql-bridge');
  vi.mocked(execSqlScript).mockResolvedValue({ outcomes: [{ result: { columns: [], rows: [], rowsAffected: 0, truncated: false }, elapsedMs: 1 }], transaction: 'none' });
  editorView().dispatch({ changes: { from: 0, to: editorView().state.doc.length, insert: sql } });
  fireEvent.click(screen.getByRole('button', { name: /^Run/ }));
  await waitFor(() => expect(execSqlScript).toHaveBeenCalled());
}

describe('SqlConsole schema reload', () => {
  it('offers a reload after a CREATE TABLE, and the reload asks the host and tells every pane', async () => {
    builder.getBuilderSchema.mockRejectedValue(new Error('no schema in this test'));
    bridge.send.mockResolvedValue({ tables: 3 });
    const heard = vi.fn();
    window.addEventListener(SCHEMA_RELOADED_EVENT, heard);
    render(<SqlConsole provider="sqlite" />);

    await run('CREATE TABLE chat_conversations (id INTEGER PRIMARY KEY)');
    const notice = await screen.findByText(/The schema changed/);
    const offer = notice.parentElement!.querySelector('button')!;
    expect(offer.textContent).toBe('Reload schema');
    fireEvent.click(offer);

    await screen.findByText('Schema reloaded: 3 tables.');
    expect(bridge.send).toHaveBeenCalledWith('schema-reload', {}, expect.anything());
    expect(heard).toHaveBeenCalledTimes(1);
    expect((heard.mock.calls[0][0] as CustomEvent).detail).toEqual({ tables: 3 });
    expect(screen.queryByText(/The schema changed/)).toBeNull();
    // Completion reads the new schema too: once on mount, once after the reload.
    await waitFor(() => expect(builder.getBuilderSchema).toHaveBeenCalledTimes(2));
    window.removeEventListener(SCHEMA_RELOADED_EVENT, heard);
  });

  it('does not offer a reload after a statement that leaves the schema alone', async () => {
    builder.getBuilderSchema.mockRejectedValue(new Error('no schema in this test'));
    render(<SqlConsole provider="sqlite" />);

    await run("UPDATE posts SET title = 'created'");
    await screen.findByText(/· 0 rows affected/);

    expect(screen.queryByText(/The schema changed/)).toBeNull();
  });

  it('keeps a Reload schema button in the toolbar and says why a reload failed', async () => {
    builder.getBuilderSchema.mockRejectedValue(new Error('no schema in this test'));
    const { BridgeError } = await import('./lib/native-bridge');
    bridge.send.mockRejectedValue(new BridgeError('error', "Selector 'main.gone' matches nothing"));
    render(<SqlConsole provider="sqlite" />);

    fireEvent.click(screen.getByRole('button', { name: 'Reload schema' }));

    expect((await screen.findByRole('alert')).textContent).toContain("The schema could not be reloaded: Selector 'main.gone' matches nothing");
  });
});

describe('isSchemaChangingStatement', () => {
  it.each([
    'CREATE TABLE t (id int)',
    '  alter table t add c int',
    'DROP VIEW v',
    'RENAME TABLE a TO b',
    '-- make it\nCREATE INDEX ix ON t (c)',
    '/* x */ create view v as select 1',
  ])('counts %j', (sql) => expect(isSchemaChangingStatement(sql)).toBe(true));

  it.each([
    'SELECT * FROM created',
    "UPDATE t SET note = 'drop table'",
    'INSERT INTO alter_log VALUES (1)',
    'createdAt',
  ])('does not count %j', (sql) => expect(isSchemaChangingStatement(sql)).toBe(false));
});
