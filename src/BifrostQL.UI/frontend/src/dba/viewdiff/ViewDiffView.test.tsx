// @vitest-environment jsdom
import { cleanup, fireEvent, render, screen, within } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import type { DbaViewDiff } from '../types';

const diff: DbaViewDiff = {
  table: { schema: 'main', name: 'notes' },
  profile: 'default',
  columns: [
    { name: 'id', dataType: 'int', isKey: true, api: { graphQlName: 'id', label: null }, reason: null },
    { name: 'body', dataType: 'text', isKey: false, api: { graphQlName: 'body', label: 'Note text' }, reason: 'label' },
    { name: 'secret', dataType: 'text', isKey: false, api: null, reason: 'hidden' },
  ],
  rows: [
    { key: '1', inRaw: true, inApi: true, reason: null, diffCells: [], raw: { id: 1, body: 'kept', secret: 's1' }, api: { id: 1, body: 'kept' } },
    { key: '2', inRaw: true, inApi: false, reason: 'soft-deleted', diffCells: [], raw: { id: 2, body: 'gone', secret: 's2' }, api: null },
    { key: '3', inRaw: true, inApi: true, reason: null, diffCells: ['body'], raw: { id: 3, body: 'raw' }, api: { id: 3, body: 'masked' } },
  ],
  graphQl: { raw: '# raw', api: 'query ViewDiff { notes { data { id body } } }' },
  sql: { raw: 'SELECT "id", "body", "secret" FROM "main"."notes"', api: 'SELECT ... WHERE "deleted_at" IS NULL' },
  appliedRules: [{ key: 'soft-delete', value: 'deleted_at', effect: 'Rows with a deleted_at value are left out of the API.' }],
  apiRefusal: null,
  truncated: false,
};

const viewDiff = vi.fn((_req: unknown, _o?: unknown) => Promise.resolve({ status: 'ok', data: diff, unavailable: null, partial: [] }));
vi.mock('../dba-bridge', () => ({ dbaViewDiff: (req: unknown, o: unknown) => viewDiff(req, o) }));
vi.mock('../../lib/builder-bridge', () => ({
  getBuilderSchema: () => Promise.resolve({ tables: [{ schema: 'main', name: 'notes', qualified: 'main.notes', graphQlName: 'notes' }], columns: [], relationships: [] }),
}));

vi.mock('../../profiles/api-profiles', () => ({
  DEFAULT_PROFILES: [{ id: 'default', label: 'Database (raw)', serverProfile: null }],
  fetchProfiles: () => Promise.resolve({
    status: 'ok',
    profiles: [
      { id: 'default', label: 'Database (raw)', serverProfile: null },
      { id: 'reporting', label: 'Reporting', serverProfile: 'reporting' },
    ],
  }),
}));

const { ViewDiffView, rowsFor } = await import('./ViewDiffView');

afterEach(() => { cleanup(); viewDiff.mockClear(); });

describe('rowsFor', () => {
  it('Raw shows all rows, API only served rows, Diff only rows that differ', () => {
    expect(rowsFor(diff, 'raw').map((r) => r.key)).toEqual(['1', '2', '3']);
    expect(rowsFor(diff, 'api').map((r) => r.key)).toEqual(['1', '3']);
    expect(rowsFor(diff, 'diff').map((r) => r.key)).toEqual(['2', '3']);
  });
});

describe('ViewDiffView', () => {
  it('shows the reason chips, stripes the hidden column and opens both queries', async () => {
    render(<ViewDiffView focus={{ tab: 'viewdiff', schema: 'main', table: 'notes', nonce: 1 }} />);
    expect(await screen.findByText('Soft-deleted')).toBeTruthy();
    expect(viewDiff.mock.calls[0][0]).toEqual({ schema: 'main', table: 'notes', profile: undefined, limit: 100, offset: 0 });

    const secretHeader = screen.getByRole('columnheader', { name: /secret/ });
    expect(secretHeader.className).toContain('dba-dt-striped');
    expect(within(secretHeader).getByText('Hidden in API')).toBeTruthy();
    expect(screen.getByText(/Labelled in API: Note text/)).toBeTruthy();
    expect(screen.getByText(/API shows masked/)).toBeTruthy();

    fireEvent.click(screen.getByRole('button', { name: 'API' }));
    expect(screen.queryByText('Soft-deleted')).toBeNull();
    expect(screen.queryByRole('columnheader', { name: /secret/ })).toBeNull();
    expect(screen.getByRole('columnheader', { name: 'Note text' })).toBeTruthy();

    fireEvent.click(screen.getByRole('button', { name: 'Show queries' }));
    expect(screen.getByLabelText('API SQL').textContent).toContain('"deleted_at" IS NULL');
    expect(screen.getByLabelText('Raw SQL').textContent).toContain('"secret"');
  });

  it('offers the server profiles and sends the chosen one; the raw default sends none', async () => {
    render(<ViewDiffView focus={{ tab: 'viewdiff', schema: 'main', table: 'notes', nonce: 1 }} />);
    await screen.findByText('Soft-deleted');
    const picker = screen.getByLabelText('API profile') as HTMLSelectElement;
    await screen.findByRole('option', { name: 'Reporting' });
    fireEvent.change(picker, { target: { value: 'reporting' } });
    await vi.waitFor(() => expect(viewDiff).toHaveBeenCalledTimes(2));
    expect(viewDiff.mock.calls[1][0]).toMatchObject({ profile: 'reporting', offset: 0 });
    fireEvent.change(picker, { target: { value: '' } });
    await vi.waitFor(() => expect(viewDiff).toHaveBeenCalledTimes(3));
    expect((viewDiff.mock.calls[2][0] as { profile?: string }).profile).toBeUndefined();
  });

  it("marks SQL NULL apart from the text 'NULL' and clamps a long value with the whole text in its tooltip (H-05, H-06)", async () => {
    const long = 'W'.repeat(200);
    viewDiff.mockImplementationOnce(() => Promise.resolve({
      status: 'ok', unavailable: null, partial: [],
      data: { ...diff, rows: [
        { key: '7', inRaw: true, inApi: false, reason: null, diffCells: [], raw: { id: 7, body: null, secret: 'NULL' }, api: null },
        { key: '8', inRaw: true, inApi: false, reason: null, diffCells: [], raw: { id: 8, body: long, secret: null }, api: null },
      ] },
    }));
    render(<ViewDiffView focus={{ tab: 'viewdiff', schema: 'main', table: 'notes', nonce: 1 }} />);
    const row7 = (await screen.findByText('7')).closest('tr')!;
    const [realNull, textNull] = within(row7).getAllByText('NULL');
    expect(realNull.className).toBe('dba-null');
    expect(textNull.className).toBe('dba-dt-value');

    const longCell = screen.getByText(long);
    expect(longCell.className).toBe('dba-dt-value');
    expect(longCell.getAttribute('title')).toBe(long);
  });

  it("tells the API's SQL NULL from its text 'NULL' in a changed cell's tooltip and screen-reader note", async () => {
    viewDiff.mockImplementationOnce(() => Promise.resolve({
      status: 'ok', unavailable: null, partial: [],
      data: { ...diff, rows: [
        { key: '9', inRaw: true, inApi: true, reason: null, diffCells: ['body', 'secret'], raw: { id: 9, body: 'alpha', secret: 'beta' }, api: { id: 9, body: null, secret: 'NULL' } },
      ] },
    }));
    render(<ViewDiffView focus={{ tab: 'viewdiff', schema: 'main', table: 'notes', nonce: 1 }} />);
    const realNull = (await screen.findByText('alpha')).closest('td')!;
    const textNull = screen.getByText('beta').closest('td')!;
    expect(realNull.getAttribute('title')).toBe('API: NULL');
    expect(textNull.getAttribute('title')).toBe("API: 'NULL'");
    expect(realNull.textContent).toContain('(API shows NULL)');
    expect(textNull.textContent).toContain("(API shows 'NULL')");
  });
});
