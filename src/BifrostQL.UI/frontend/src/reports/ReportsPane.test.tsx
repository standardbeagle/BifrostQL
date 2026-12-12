// @vitest-environment jsdom
/**
 * UI-031: the Reports pane listed and ran saved reports, but nothing in the UI
 * called saveReport, so no report could ever be made. These tests drive the
 * editor the pane now carries, through to the saved-object store.
 */
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import type { SavedObject } from '@standardbeagle/edit-db';

vi.mock('./report-runner', () => ({
  ReportRunner: ({ definition }: { definition: { pageHeader?: { title?: string }; columns: Array<{ column: string }> } }) =>
    <div data-testid="runner">{definition.pageHeader?.title}: {definition.columns.map((c) => c.column).join(',')}</div>,
}));

import { ReportsPane } from './ReportsPane';
import { parseReportDefinition } from './report-definition';
import { splitProblems } from '../split-layout.testkit';

afterEach(cleanup);

function memoryStore(initial: SavedObject[] = []) {
  const objects = [...initial];
  return {
    objects,
    list: vi.fn(async () => [...objects]),
    get: vi.fn(),
    put: vi.fn(async (object: SavedObject) => {
      const stored = { ...object, version: (object.version ?? 0) + 1 };
      const index = objects.findIndex((item) => item.id === object.id);
      if (index >= 0) objects[index] = stored; else objects.push(stored);
      return stored;
    }),
    remove: vi.fn(async (_type: string, id: string) => {
      const index = objects.findIndex((item) => item.id === id);
      if (index >= 0) objects.splice(index, 1);
    }),
  };
}

const fetcher = {
  query: vi.fn(async () => ({ _dbSchema: [
    { graphQlName: 'orders', columns: [{ graphQlName: 'id' }, { graphQlName: 'status' }, { graphQlName: 'total' }] },
    { graphQlName: 'customers', columns: [{ graphQlName: 'id' }] },
  ] })),
};

describe('ReportsPane', () => {
  it('makes a new report and saves it to the saved-object store', async () => {
    const store = memoryStore();
    render(<ReportsPane fetcher={fetcher as never} store={store as never} />);

    fireEvent.click(screen.getByRole('button', { name: 'New report' }));
    const editor = screen.getByRole('form', { name: 'Report editor' });
    fireEvent.change(within(editor).getByLabelText('Report name'), { target: { value: 'Orders by status' } });
    await within(editor).findByRole('option', { name: 'Orders' });
    fireEvent.change(within(editor).getByLabelText('Report table'), { target: { value: 'orders' } });
    fireEvent.click(within(editor).getByRole('checkbox', { name: 'ID' }));
    fireEvent.click(within(editor).getByRole('checkbox', { name: 'Total' }));
    fireEvent.change(within(editor).getByLabelText('Report group by'), { target: { value: 'status' } });
    fireEvent.click(within(editor).getByRole('button', { name: 'Save report' }));

    await waitFor(() => expect(store.put).toHaveBeenCalledTimes(1));
    const saved = store.put.mock.calls[0][0];
    expect(saved).toMatchObject({ type: 'report', name: 'Orders by status', version: 0 });
    // The stored definition is one the runner accepts.
    expect(parseReportDefinition(saved.definition)).toMatchObject({
      source: { kind: 'table', table: 'orders' },
      columns: [{ column: 'id' }, { column: 'total' }],
      groupBands: [{ column: 'status', totals: [{ op: 'count' }] }],
      grandTotals: [{ op: 'count' }],
      pageHeader: { title: 'Orders by status' },
    });
    // It is listed, selected and running.
    expect(await screen.findByRole('button', { name: 'Orders by status', pressed: true })).toBeTruthy();
    expect(screen.getByTestId('runner').textContent).toBe('Orders by status: id,total');
  });

  it('will not save a report with no columns, and says what is missing', async () => {
    render(<ReportsPane fetcher={fetcher as never} store={memoryStore() as never} />);
    fireEvent.click(screen.getByRole('button', { name: 'New report' }));
    const editor = screen.getByRole('form', { name: 'Report editor' });
    await within(editor).findByRole('option', { name: 'Orders' });
    fireEvent.change(within(editor).getByLabelText('Report table'), { target: { value: 'orders' } });

    expect((within(editor).getByRole('button', { name: 'Save report' }) as HTMLButtonElement).disabled).toBe(true);
    expect(within(editor).getByText(/at least one column/)).toBeTruthy();
  });

  it('edits a saved report in place (same id) and deletes it after an in-app confirm', async () => {
    const existing: SavedObject = { id: 'r1', type: 'report', name: 'Old', version: 4, definition: { source: { kind: 'table', table: 'orders' }, columns: [{ column: 'id' }], pageHeader: { title: 'Old' } } };
    const store = memoryStore([existing]);
    render(<ReportsPane fetcher={fetcher as never} store={store as never} />);

    fireEvent.click(await screen.findByRole('button', { name: 'Old' }));
    fireEvent.click(screen.getByRole('button', { name: 'Edit report' }));
    const editor = screen.getByRole('form', { name: 'Report editor' });
    fireEvent.change(within(editor).getByLabelText('Report name'), { target: { value: 'Renamed' } });
    fireEvent.click(within(editor).getByRole('button', { name: 'Save report' }));
    await waitFor(() => expect(store.put).toHaveBeenCalledTimes(1));
    expect(store.put.mock.calls[0][0]).toMatchObject({ id: 'r1', version: 4, name: 'Renamed' });

    fireEvent.click(await screen.findByRole('button', { name: 'Delete report' }));
    const dialog = await screen.findByRole('dialog', { name: 'Delete report?' });
    fireEvent.click(within(dialog).getByRole('button', { name: 'Delete' }));
    await waitFor(() => expect(store.remove).toHaveBeenCalledWith('report', 'r1'));
    expect(screen.queryByRole('button', { name: 'Renamed' })).toBeNull();
  });
});

// H-49: a report on `attachment` offered its bytes as a column and a group, and printed them as base64.
describe('ReportsPane binary columns', () => {
  it('offers no binary column as a report column or a group', async () => {
    const binaryFetcher = { query: vi.fn(async () => ({ _dbSchema: [
      { graphQlName: 'attachment', columns: [{ graphQlName: 'id', dbType: 'int' }, { graphQlName: 'mime_type', dbType: 'varchar' }, { graphQlName: 'content', dbType: 'varbinary' }, { graphQlName: 'thumbnail', dbType: 'image' }] },
    ] })) };
    render(<ReportsPane fetcher={binaryFetcher as never} store={memoryStore() as never} />);
    fireEvent.click(screen.getByRole('button', { name: 'New report' }));
    const editor = screen.getByRole('form', { name: 'Report editor' });
    await within(editor).findByRole('option', { name: 'Attachment' });
    fireEvent.change(within(editor).getByLabelText('Report table'), { target: { value: 'attachment' } });
    // Control: the readable columns are offered.
    expect(within(editor).getByRole('checkbox', { name: 'MIME Type' })).toBeTruthy();
    expect(within(editor).queryByRole('checkbox', { name: 'Content' })).toBeNull();
    expect(within(editor).queryByRole('checkbox', { name: 'Thumbnail' })).toBeNull();
    const groups = [...(within(editor).getByLabelText('Report group by') as HTMLSelectElement).options].map((option) => option.textContent);
    expect(groups).toEqual(['No grouping', 'ID', 'MIME Type']);
  });
});

// A-20's sibling: New report and picking a saved report dropped an edited draft.
describe('an unsaved report draft', () => {
  it('asks before New report discards it, and keeps it on Cancel', async () => {
    render(<ReportsPane fetcher={fetcher as never} store={memoryStore() as never} />);
    fireEvent.click(await screen.findByRole('button', { name: 'New report' }));
    fireEvent.change(screen.getByLabelText('Report name'), { target: { value: 'Draft' } });
    fireEvent.click(screen.getByRole('button', { name: 'New report' }));
    const dialog = await screen.findByRole('dialog');
    expect(dialog.textContent).toContain('The report has unsaved changes. Discard them and start a new report?');
    fireEvent.click(within(dialog).getByRole('button', { name: 'Cancel' }));
    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
    expect((screen.getByLabelText('Report name') as HTMLInputElement).value).toBe('Draft');
  });

  it('opens a new editor without asking when nothing was typed', async () => {
    render(<ReportsPane fetcher={fetcher as never} store={memoryStore() as never} />);
    fireEvent.click(await screen.findByRole('button', { name: 'New report' }));
    fireEvent.click(screen.getByRole('button', { name: 'New report' }));
    expect(screen.queryByRole('dialog')).toBeNull();
  });
});

// A-23: at 375 px the saved-report list kept 13rem beside the editor and the
// Table selector ran 16 px past the window. The pane is the shared
// .bifrost-split, which puts the list above the editor below 640 px.
describe('ReportsPane in a narrow window', () => {
  it('puts the saved-report list and the editor in the shared split', async () => {
    render(<ReportsPane fetcher={fetcher as never} store={memoryStore() as never} />);
    fireEvent.click(screen.getByRole('button', { name: 'New report' }));
    const side = screen.getByRole('navigation', { name: 'Saved reports' });
    const main = screen.getByRole('form', { name: 'Report editor' }).parentElement!;
    expect(splitProblems(side.parentElement!, side, main)).toEqual([]);
  });
});
