// @vitest-environment jsdom
/**
 * A-08: the Performance pane's data-tools pickers listed the tables of their first
 * mount; a table made since stayed out until a browser refresh. They read again on
 * `bifrost:schema-reloaded`.
 */
import { afterEach, describe, expect, it, vi } from 'vitest';
import { act, cleanup, renderHook, waitFor } from '@testing-library/react';

const bridge = vi.hoisted(() => ({ getBuilderSchema: vi.fn() }));
vi.mock('../../lib/builder-bridge', () => bridge);

import { useBuilderSchema } from './TablePicker';
import { SCHEMA_RELOADED_EVENT } from '../../lib/schema-reload';

afterEach(() => { cleanup(); vi.clearAllMocks(); });

const schemaOf = (...names: string[]) => ({
  tables: names.map((name) => ({ schema: 'main', name, qualified: `main.${name}`, graphQlName: name })),
  columns: [], relationships: [],
});

describe('useBuilderSchema after a schema reload', () => {
  it('reads the tables again', async () => {
    bridge.getBuilderSchema.mockResolvedValue(schemaOf('orders'));
    const { result } = renderHook(() => useBuilderSchema());
    await waitFor(() => expect(result.current.schema?.tables.map((t) => t.name)).toEqual(['orders']));

    bridge.getBuilderSchema.mockResolvedValue(schemaOf('orders', 'qa_second'));
    act(() => { window.dispatchEvent(new CustomEvent(SCHEMA_RELOADED_EVENT, { detail: { tables: 2 } })); });

    await waitFor(() => expect(result.current.schema?.tables.map((t) => t.name)).toEqual(['orders', 'qa_second']));
    expect(bridge.getBuilderSchema).toHaveBeenCalledTimes(2);
  });
});
