// @vitest-environment jsdom
import { describe, expect, it, vi } from 'vitest';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';

const saveTextFileNative = vi.fn(async () => ({ saved: true, path: 'x.csv' }));
vi.mock('../../lib/file-bridge', () => ({ saveTextFileNative: (...args: unknown[]) => saveTextFileNative(...(args as [])) }));

import { SankeyFlow } from './SankeyFlow';
import type { Flow } from './flows';

describe('SankeyFlow CSV file', () => {
  // Excel reads a CSV as UTF-8 only with the byte-order mark.
  it('starts with a UTF-8 BOM, like every other CSV file', async () => {
    const flow: Flow = { nodes: [{ id: 'a', name: 'Åse' }, { id: 'b', name: 'b' }], links: [{ source: 0, target: 1, value: 3 }], notes: [], unit: 'rows' } as unknown as Flow;
    render(<SankeyFlow flow={flow} title="Space" fileName="space" />);
    fireEvent.click(screen.getByRole('button', { name: /save csv/i }));
    await waitFor(() => expect(saveTextFileNative).toHaveBeenCalled());
    expect((saveTextFileNative.mock.calls[0] as unknown as string[])[1].charCodeAt(0)).toBe(0xfeff);
  });
});
