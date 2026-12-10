// @vitest-environment jsdom
import { afterEach, describe, expect, it } from 'vitest';
import { cleanup, render, screen, within } from '@testing-library/react';
import { diffRules, diffTools, enumValues, type ToolDefinition } from './tool-diff';
import { ToolPreview } from './MetadataPane';
import { serverSnippet } from './server-snippet';

// The shape AggregateChatConnector writes: column enums under groupBy, measures and filters,
// beside non-column enums (fn, direction).
function aggregateTool(columns: string[]): ToolDefinition {
  const columnEnum = { type: 'string', enum: columns };
  return {
    name: 'aggregate_Product',
    description: 'Group and measure Product rows.',
    inputSchema: {
      type: 'object',
      properties: {
        groupBy: { type: 'array', items: columnEnum },
        measures: { type: 'array', items: { type: 'object', properties: { fn: { type: 'string', enum: ['count', 'sum'] }, column: columnEnum } } },
        orderBy: { type: 'array', items: { type: 'object', properties: { direction: { type: 'string', enum: ['asc', 'desc'] } } } },
      },
    },
  };
}
const explore = (columns: string[]): ToolDefinition => ({ name: 'explore_Product', description: 'Read Product rows.', inputSchema: { properties: { columns: { items: { enum: columns } } } } });
const COLUMNS = new Set(['id', 'name', 'unit_cost', 'email']);
afterEach(cleanup);

describe('the assistant tools diff', () => {
  it('reads every enum value in a schema', () => {
    expect(enumValues(aggregateTool(['id', 'unit_cost']).inputSchema)).toEqual(['id', 'unit_cost', 'count', 'sum', 'asc', 'desc']);
  });

  it('marks a column the draft hides as removed from the tool, and keeps the rest', () => {
    const diff = diffTools([aggregateTool(['id', 'name', 'unit_cost'])], [aggregateTool(['id', 'name'])], COLUMNS);
    expect(diff).toEqual([{
      name: 'aggregate_Product', status: 'same', description: 'Group and measure Product rows.',
      columns: [{ name: 'id', status: 'same' }, { name: 'name', status: 'same' }, { name: 'unit_cost', status: 'removed' }],
    }]);
  });

  it('marks tools the draft adds and drops', () => {
    const diff = diffTools([explore(['id'])], [aggregateTool(['id'])], COLUMNS);
    expect(diff.map((d) => [d.name, d.status])).toEqual([['aggregate_Product', 'added'], ['explore_Product', 'removed']]);
    expect(diff[1].columns).toEqual([{ name: 'id', status: 'removed' }]);
  });

  it('renders the removed column struck through and named as removed', () => {
    const diff = diffTools([aggregateTool(['id', 'name', 'unit_cost'])], [aggregateTool(['id', 'name'])], COLUMNS);
    render(<ToolPreview diff={diff} baseline="the applied version of this profile" />);

    const list = screen.getByRole('list', { name: 'Columns of aggregate_Product' });
    const removed = within(list).getByText('unit_cost');
    expect(removed.tagName).toBe('DEL');
    expect(removed.closest('li')?.className).toContain('bifrost-metadata-column--removed');
    expect(removed.textContent).toBe('unit_cost (removed)');
    // The kept ones carry no mark.
    const kept = within(list).getByText('name');
    expect(kept.tagName).toBe('LI');
    expect(kept.className).toContain('bifrost-metadata-column--same');
    expect(list.querySelectorAll('del')).toHaveLength(1);
  });

  it('lists the rules an apply adds and removes', () => {
    expect(diffRules(['a', 'b'], ['b', 'c'])).toEqual({ added: ['c'], removed: ['a'] });
  });
});

describe('copy for server', () => {
  it('writes the BifrostQL:Profiles section the Host binder reads, and pins /_chat to it', () => {
    const snippet = JSON.parse(serverSnippet({ name: 'sales', label: 'Sales assistant', metadata: ['main.Product.unit_cost { visibility: hidden }'], modules: null }));
    expect(snippet).toEqual({
      BifrostQL: {
        Profiles: { sales: { label: 'Sales assistant', metadata: ['main.Product.unit_cost { visibility: hidden }'] } },
        Chat: { Profile: 'sales' },
      },
    });
  });
});
