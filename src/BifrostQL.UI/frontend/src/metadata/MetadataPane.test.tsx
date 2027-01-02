// @vitest-environment jsdom
/**
 * The Metadata pane's wiring over a fake bridge: the switches send the rules they generate,
 * a refusal names its rule, and Apply saves then applies the same profile and tells the shell.
 */
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import type { ProfileDefinition, ProfileState } from './metadata-bridge';

const bridge = vi.hoisted(() => ({
  getProfiles: vi.fn(),
  validateProfile: vi.fn(),
  saveProfile: vi.fn(),
  applyProfile: vi.fn(),
  previewTools: vi.fn(),
}));
vi.mock('./metadata-bridge', () => bridge);

import { MetadataPane } from './MetadataPane';
import { splitProblems } from '../split-layout.testkit';

const STATE: ProfileState = {
  profiles: [],
  bundled: [],
  source: 'none',
  applied: [],
  tables: [{
    schema: 'main', name: 'Product', graphQlName: 'Product',
    columns: [
      { name: 'id', graphQlName: 'id', dataType: 'INTEGER', isKey: true },
      { name: 'name', graphQlName: 'name', dataType: 'TEXT', isKey: false },
      { name: 'unit_cost', graphQlName: 'unit_cost', dataType: 'REAL', isKey: false },
    ],
  }],
};

const aggregate = (columns: string[]) => ({ name: 'aggregate_Product', description: 'Group Product rows.', inputSchema: { properties: { groupBy: { items: { enum: columns } } } } });

beforeEach(() => {
  bridge.getProfiles.mockResolvedValue(STATE);
  bridge.validateProfile.mockResolvedValue([]);
  bridge.saveProfile.mockResolvedValue(undefined);
  bridge.applyProfile.mockResolvedValue(undefined);
  bridge.previewTools.mockImplementation(async (request: { profile?: ProfileDefinition }) => {
    const hidden = (request.profile?.metadata ?? []).some((r) => r.includes('unit_cost { visibility: hidden'));
    return [aggregate(hidden ? ['id', 'name'] : ['id', 'name', 'unit_cost'])];
  });
});
afterEach(() => { cleanup(); vi.clearAllMocks(); });

async function newProfile() {
  render(<MetadataPane onApplied={onApplied} />);
  fireEvent.click(await screen.findByRole('button', { name: 'New profile' }));
  fireEvent.change(screen.getByLabelText(/Profile name/), { target: { value: 'sales' } });
  fireEvent.change(screen.getByLabelText(/^Label/), { target: { value: 'Sales assistant' } });
  fireEvent.click(screen.getByRole('switch', { name: 'Expose to assistant: Product' }));
  fireEvent.click(screen.getByRole('button', { name: 'Edit Product' }));
  fireEvent.click(screen.getByRole('switch', { name: 'Visible: Product.unit_cost' }));
}
const onApplied = vi.fn();

describe('MetadataPane', () => {
  it('validates the rules the switches generate and shows the hidden column leaving the tool', async () => {
    await newProfile();
    fireEvent.click(screen.getByRole('button', { name: 'Validate' }));

    await waitFor(() => expect(bridge.validateProfile).toHaveBeenCalledTimes(1));
    expect(bridge.validateProfile.mock.calls[0][0]).toEqual({
      name: 'sales', label: 'Sales assistant', modules: null, requireRole: null, allowWidening: false,
      metadata: ['main.Product { chat-connector: explore }', 'main.Product.unit_cost { visibility: hidden }'],
    });
    const columns = await screen.findByRole('list', { name: 'Columns of aggregate_Product' });
    expect(within(columns).getByText('unit_cost').tagName).toBe('DEL');
    expect(screen.getByText(/Compared with this profile with nothing hidden/)).toBeTruthy();
  });

  it("writes a table's name as title and shows it in the table's heading", async () => {
    await newProfile();
    fireEvent.change(screen.getByLabelText('Table title'), { target: { value: 'Products' } });
    fireEvent.change(screen.getByLabelText('Column that labels a row'), { target: { value: 'name' } });

    expect(screen.getByRole('rowheader', { name: /^Product\s*\(Products\)$/ })).toBeTruthy();
    expect(screen.getByRole('group', { name: /^Product\s*\(Products\)$/ })).toBeTruthy();
    fireEvent.click(screen.getByRole('tab', { name: 'Rules' }));
    expect((screen.getByLabelText('Rules, one per line') as HTMLTextAreaElement).value)
      .toContain('main.Product { title: Products; label: name; chat-connector: explore }');
  });

  it("names the rule the runtime refused, with the runtime's message", async () => {
    bridge.validateProfile.mockResolvedValue([{ ruleIndex: 1, message: "  main.Product.unit_cost [visibilty]: unrecognized column metadata key." }]);
    await newProfile();
    fireEvent.click(screen.getByRole('tab', { name: 'Rules' }));
    const text = screen.getByLabelText('Rules, one per line') as HTMLTextAreaElement;
    expect(text.value).toBe('main.Product { chat-connector: explore }\nmain.Product.unit_cost { visibility: hidden }');
    fireEvent.change(text, { target: { value: 'main.Product { chat-connector: explore }\nmain.Product.unit_cost { visibilty: hidden }' } });
    fireEvent.blur(text);
    fireEvent.click(screen.getByRole('button', { name: 'Validate' }));

    const alert = await screen.findByRole('alert');
    expect(within(alert).getByText('Rule 2')).toBeTruthy();
    expect(alert.textContent).toContain('main.Product.unit_cost { visibilty: hidden }');
    expect(alert.textContent).toContain('[visibilty]: unrecognized column metadata key');
    expect(bridge.validateProfile.mock.calls[0][0].metadata).toEqual(['main.Product { chat-connector: explore }', 'main.Product.unit_cost { visibilty: hidden }']);
  });

  it('applies by saving, applying the same name, and telling the shell', async () => {
    await newProfile();
    fireEvent.click(screen.getByRole('button', { name: 'Apply' }));
    const dialog = await screen.findByRole('dialog');
    expect(dialog.textContent).toContain('Adds 2 rules');
    fireEvent.click(within(dialog).getByRole('button', { name: 'Apply' }));

    await waitFor(() => expect(onApplied).toHaveBeenCalledWith('sales'));
    expect(bridge.saveProfile.mock.calls[0][0].metadata).toContain('main.Product.unit_cost { visibility: hidden }');
    expect(bridge.applyProfile).toHaveBeenCalledWith('sales');
    expect(bridge.saveProfile.mock.invocationCallOrder[0]).toBeLessThan(bridge.applyProfile.mock.invocationCallOrder[0]);
  });
});

// H-25: dbo.Customer and sales.Customer both read "Visible: Customer", so the
// two switches could not be told apart on screen or by a screen reader.
describe('MetadataPane table names', () => {
  it('qualifies a table name with its schema only when another schema shares it', async () => {
    const columns = [{ name: 'id', graphQlName: 'id', dataType: 'int', isKey: true }];
    bridge.getProfiles.mockResolvedValue({
      ...STATE,
      tables: [
        { schema: 'dbo', name: 'Customer', graphQlName: 'Customer', columns },
        { schema: 'sales', name: 'Customer', graphQlName: 'sales_Customer', columns },
        { schema: 'dbo', name: 'Product', graphQlName: 'Product', columns },
      ],
    });
    render(<MetadataPane onApplied={onApplied} />);
    fireEvent.click(await screen.findByRole('button', { name: 'New profile' }));

    expect(screen.getByRole('switch', { name: 'Visible: dbo.Customer' })).toBeTruthy();
    expect(screen.getByRole('switch', { name: 'Visible: sales.Customer' })).toBeTruthy();
    expect(screen.getByRole('switch', { name: 'Visible: Product' })).toBeTruthy();
    expect(screen.queryByRole('switch', { name: 'Visible: Customer' })).toBeNull();
  });
});

// A-06: at 375 px the profiles rail (13rem) and "What the assistant sees"
// (22rem) sat beside the editor and left it no width. The pane is the shared
// .bifrost-split: the rail a side, the assistant panel a side after the editor.
describe('MetadataPane in a narrow window', () => {
  it('puts the rail, the editor and the assistant panel in the shared split', async () => {
    await newProfile();
    const rail = screen.getByRole('navigation', { name: 'Metadata profiles' });
    const assistant = screen.getByRole('region', { name: 'What the assistant sees' });
    const main = rail.parentElement!.querySelector<HTMLElement>(':scope > .bifrost-metadata-pane__main')!;
    expect(splitProblems(rail.parentElement!, rail, main)).toEqual([]);
    expect(splitProblems(rail.parentElement!, assistant, main)).toEqual([]);
    expect(assistant.classList.contains('bifrost-split__side--end')).toBe(true);
  });
});

describe("MetadataPane status line", () => {
  it("drops \"Saved\" once the profile is changed", async () => {
    await newProfile();
    fireEvent.click(screen.getByRole('button', { name: 'Save' }));
    await screen.findByText('Saved "Sales assistant".');
    // The first "Label" field is the profile's own; the table editor open below has column ones.
    fireEvent.change(screen.getAllByLabelText(/^Label/)[0], { target: { value: 'Sales' } });
    expect(screen.queryByText('Saved "Sales assistant".')).toBeNull();
  });
});
