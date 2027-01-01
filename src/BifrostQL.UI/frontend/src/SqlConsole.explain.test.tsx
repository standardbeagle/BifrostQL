// @vitest-environment jsdom
/** The console's Explain and Explain (run) buttons (DBA slice C): exactly one statement opens the plan dialog. */
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { act, cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { EditorSelection } from '@codemirror/state';
import { EditorView } from '@codemirror/view';

vi.mock('./lib/sql-bridge', () => ({
  isSqlBridgeAvailable: () => true,
  execSqlScript: vi.fn(),
}));
vi.mock('./lib/builder-bridge', () => ({
  getBuilderSchema: () => Promise.reject(new Error('no schema in this test')),
}));
const plan = vi.fn();
vi.mock('./dba/dba-bridge', () => ({ dbaPlan: (...args: unknown[]) => plan(...args) }));

import { SqlConsole } from './SqlConsole';

const editorView = () => EditorView.findFromDOM(document.querySelector('.cm-editor') as HTMLElement)!;

function type(text: string, selection?: [number, number]) {
  const view = editorView();
  act(() => {
    view.dispatch({ changes: { from: 0, to: view.state.doc.length, insert: text } });
    if (selection) view.dispatch({ selection: EditorSelection.single(selection[0], selection[1]) });
  });
}

// Braces: a function returned from beforeEach is run as its teardown, and mockReset returns the mock.
beforeEach(() => {
  plan.mockReset();
  plan.mockReturnValue(new Promise(() => {}));
});
afterEach(() => {
  cleanup();
  window.localStorage.clear();
});

describe('SqlConsole Explain', () => {
  it('explains the one statement in the buffer as an estimated plan', async () => {
    render(<SqlConsole provider="sqlite" />);
    type('SELECT * FROM orders WHERE customer_id = 1;');
    fireEvent.click(screen.getByRole('button', { name: 'Explain' }));

    expect(await screen.findByRole('dialog', { name: 'Estimated plan' })).toBeTruthy();
    expect(plan).toHaveBeenCalledWith({ statement: 'SELECT * FROM orders WHERE customer_id = 1', mode: 'estimated' }, expect.anything());
  });

  it('explains only the selected statement, and Explain (run) asks for the actual plan', async () => {
    render(<SqlConsole provider="sqlite" />);
    const buffer = 'SELECT 1;\nUPDATE orders SET total = 0 WHERE id = 1;';
    type(buffer, [buffer.indexOf('UPDATE'), buffer.length]);
    fireEvent.click(screen.getByRole('button', { name: 'Explain (run)' }));

    expect(await screen.findByRole('dialog', { name: 'Actual plan' })).toBeTruthy();
    expect(plan).toHaveBeenCalledWith({ statement: 'UPDATE orders SET total = 0 WHERE id = 1', mode: 'actual' }, expect.anything());
  });

  it('says to pick one statement when the buffer holds two, and opens nothing', async () => {
    render(<SqlConsole provider="sqlite" />);
    type('SELECT 1; SELECT 2;');
    fireEvent.click(screen.getByRole('button', { name: 'Explain' }));

    await waitFor(() => expect(screen.getByRole('status').textContent).toBe('Explain one statement at a time: select the statement you want to explain.'));
    expect(screen.queryByRole('dialog')).toBeNull();
    expect(plan).not.toHaveBeenCalled();
  });

  it('says what to type when the buffer is empty', async () => {
    render(<SqlConsole provider="sqlite" />);
    fireEvent.click(screen.getByRole('button', { name: 'Explain' }));
    await waitFor(() => expect(screen.getByRole('status').textContent).toBe('Type a statement to explain, then press Explain.'));
    expect(plan).not.toHaveBeenCalled();
  });
});
