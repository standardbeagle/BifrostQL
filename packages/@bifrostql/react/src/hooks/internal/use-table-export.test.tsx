import { describe, it, expect, vi } from 'vitest';
import { renderHook } from '@testing-library/react';

const downloads = vi.hoisted(() => ({ count: 0 }));
vi.mock('../../utils/table-export', async (importOriginal) => ({
  ...(await importOriginal<typeof import('../../utils/table-export')>()),
  triggerDownload: () => {
    downloads.count++;
  },
}));

import { useTableExport } from './use-table-export';
import type { FetchAllResult } from '../use-bifrost-table.types';

// Found by models/table-export.kdl: an all-pages export read every page with no signal, so a table that
// unmounted mid-read still downloaded a file afterwards.
describe('useTableExport all-pages export', () => {
  it('aborts the page read when the table unmounts, and downloads nothing', async () => {
    downloads.count = 0;
    let signal: AbortSignal | undefined;
    let answer!: (v: FetchAllResult) => void;
    const fetchAll = vi.fn((s?: AbortSignal) => {
      signal = s;
      return new Promise<FetchAllResult>((resolve) => (answer = resolve));
    });
    const { result, unmount } = renderHook(() =>
      useTableExport({
        columnOrder: ['id'],
        visibleColumns: ['id'],
        columns: [{ field: 'id', header: 'Id' }],
        data: [{ id: 1 }],
        exportConfig: undefined,
        table: 'orders',
        fetchAll,
      }),
    );
    const done = result.current.exportCsv(true).catch(() => 'aborted');
    unmount();
    expect(signal?.aborted).toBe(true);
    answer({ rows: [{ id: 1 }, { id: 2 }], truncated: false, total: 2 });
    await done;
    expect(downloads.count).toBe(0);
  });

  it('an all-pages export on a mounted table downloads once', async () => {
    downloads.count = 0;
    const fetchAll = vi.fn(async (): Promise<FetchAllResult> => ({
      rows: [{ id: 1 }],
      truncated: false,
      total: 1,
    }));
    const { result } = renderHook(() =>
      useTableExport({
        columnOrder: ['id'],
        visibleColumns: ['id'],
        columns: [{ field: 'id', header: 'Id' }],
        data: [{ id: 1 }],
        exportConfig: undefined,
        table: 'orders',
        fetchAll,
      }),
    );
    await result.current.exportCsv(true);
    expect(downloads.count).toBe(1);
  });
});
