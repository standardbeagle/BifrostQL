import { useEffect } from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, render, screen, waitFor } from '@testing-library/react';
import { useQueryClient, type QueryClient } from '@tanstack/react-query';
import { DB_SCHEMA_QUERY, useBifrostMutation } from '@bifrostql/react';
import { FormRunnerHost } from '../components/form-runner-host';
import { notifyRowsChanged, useEditorQueryClient } from './editor-clients';
import { editorQueryKey } from './query-keys';

// Stands for the running form: it saves a row through its host's own cache.
const formClient = { current: null as QueryClient | null };
vi.mock('../components/form-runner', () => ({
  FormRunner: function FormRunner() {
    formClient.current = useQueryClient();
    const save = useBifrostMutation('mutation { orders(insert: {}) }');
    return <button type="button" onClick={() => save.mutate({})}>Save</button>;
  },
}));

const ROWS = editorQueryKey('grid', 'tableData', 'query { orders { data { id } } }');
const SCHEMA = editorQueryKey('grid', 'tableData', DB_SCHEMA_QUERY);

// Stands for the data editor in the next tab, holding the rows it read earlier.
let grid: QueryClient;
function Grid() {
  const client = useEditorQueryClient();
  useEffect(() => { grid = client; }, [client]);
  return null;
}

const stale = (key: readonly unknown[]) => grid.getQueryState(key)?.isInvalidated;
const seedGrid = () => {
  grid.setQueryData(ROWS, { orders: { data: [] } });
  grid.setQueryData(SCHEMA, {});
};

afterEach(cleanup);

describe('rows changed in one part of the page', () => {
  it('reach a grid that was open before the form saved', async () => {
    const definition = { table: 'orders', title: 'Orders', columns: 1 as const, fields: [] };
    render(<><Grid /><FormRunnerHost fetcher={{ query: vi.fn(async () => ({ orders: 6 })) as never }} definition={definition} /></>);
    seedGrid();

    screen.getByRole('button', { name: 'Save' }).click();

    await waitFor(() => expect(stale(ROWS)).toBe(true));
    expect(stale(SCHEMA)).toBe(false);
  });

  it('leave the grid alone when the save was refused', async () => {
    const query = vi.fn(async () => { throw new Error('refused'); });
    const definition = { table: 'orders', title: 'Orders', columns: 1 as const, fields: [] };
    render(<><Grid /><FormRunnerHost fetcher={{ query: query as never }} definition={definition} /></>);
    seedGrid();

    screen.getByRole('button', { name: 'Save' }).click();

    await waitFor(() => expect(formClient.current?.getMutationCache().getAll().at(-1)?.state.status).toBe('error'));
    expect(stale(ROWS)).toBe(false);
  });

  it('reach the grid when the host page says so', () => {
    render(<Grid />);
    seedGrid();

    notifyRowsChanged();

    expect(stale(ROWS)).toBe(true);
    expect(stale(SCHEMA)).toBe(false);
  });
});
