// @vitest-environment jsdom
/**
 * H-53: the Metadata pane listed the tables read at connect time; a table made since stayed out
 * of it, and of every rule a profile could name, until a reconnect.
 */
import { afterEach, describe, expect, it, vi } from 'vitest';
import { act, cleanup, fireEvent, render, screen } from '@testing-library/react';
import type { ProfileState } from './metadata-bridge';

const bridge = vi.hoisted(() => ({
  getProfiles: vi.fn(),
  validateProfile: vi.fn(),
  saveProfile: vi.fn(),
  applyProfile: vi.fn(),
  previewTools: vi.fn(),
}));
vi.mock('./metadata-bridge', () => bridge);
const native = vi.hoisted(() => ({ send: vi.fn() }));
vi.mock('../lib/native-bridge', async (importOriginal) => ({
  ...(await importOriginal<typeof import('../lib/native-bridge')>()),
  sendBridgeRequest: native.send,
}));

import { MetadataPane } from './MetadataPane';
import { SCHEMA_RELOADED_EVENT } from '../lib/schema-reload';

const table = (name: string) => ({ schema: 'main', name, graphQlName: name, columns: [{ name: 'id', graphQlName: 'id', dataType: 'INTEGER', isKey: true }] });
const state = (...tables: string[]): ProfileState => ({ profiles: [], bundled: [], source: 'none', applied: [], tables: tables.map(table) });

afterEach(() => { cleanup(); vi.clearAllMocks(); });

async function openNewProfile() {
  fireEvent.click(await screen.findByRole('button', { name: 'New profile' }));
}

describe('MetadataPane schema reload', () => {
  it('reloads the schema on request and lists the new table', async () => {
    bridge.getProfiles.mockResolvedValueOnce(state('Product')).mockResolvedValue(state('Product', 'chat_messages'));
    native.send.mockResolvedValue({ tables: 2 });
    render(<MetadataPane />);
    await openNewProfile();
    expect(screen.queryByRole('switch', { name: 'Expose to assistant: chat_messages' })).toBeNull();

    fireEvent.click(screen.getByRole('button', { name: 'Reload schema' }));

    expect(await screen.findByRole('switch', { name: 'Expose to assistant: chat_messages' })).toBeTruthy();
    expect(native.send).toHaveBeenCalledWith('schema-reload', {}, expect.anything());
    expect(screen.getByRole('status').textContent).toBe('Schema reloaded: 2 tables.');
  });

  it('re-reads its tables when another pane reloads the schema', async () => {
    bridge.getProfiles.mockResolvedValueOnce(state('Product')).mockResolvedValue(state('Product', 'Supplier'));
    render(<MetadataPane />);
    await openNewProfile();

    act(() => { window.dispatchEvent(new CustomEvent(SCHEMA_RELOADED_EVENT, { detail: { tables: 2 } })); });

    expect(await screen.findByRole('switch', { name: 'Expose to assistant: Supplier' })).toBeTruthy();
    expect(native.send).not.toHaveBeenCalled();
  });

  it('says why a reload failed', async () => {
    bridge.getProfiles.mockResolvedValue(state('Product'));
    native.send.mockRejectedValue(new Error('the database went away'));
    render(<MetadataPane />);
    await screen.findByRole('button', { name: 'New profile' });

    fireEvent.click(screen.getByRole('button', { name: 'Reload schema' }));

    expect((await screen.findByRole('alert')).textContent).toContain('The schema could not be reloaded: the database went away');
  });
});

// Duplicate profile labels: the picker lists profiles by label, so a copy of a bundled
// profile that kept its label could not be told apart from the original.
describe('MetadataPane copy of a bundled profile', () => {
  it('labels the copy apart from the original, which the picker also lists', async () => {
    bridge.getProfiles.mockResolvedValue({ ...state('Product'), bundled: [{ name: 'showcase', label: 'Showcase', metadata: [] }] });
    render(<MetadataPane />);

    fireEvent.click(await screen.findByRole('button', { name: 'Copy Showcase' }));

    expect((screen.getByLabelText(/Profile name/) as HTMLInputElement).value).toBe('showcase-copy');
    expect((screen.getByLabelText(/^Label/) as HTMLInputElement).value).toBe('Showcase (copy)');
  });
});
