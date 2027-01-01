// @vitest-environment node
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { renderToString } from 'react-dom/server';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { BifrostProvider } from '../components/bifrost-provider';
import {
  readFromUrl,
  writeGroupingToUrl,
  writeSearchToUrl,
  writeToUrl,
} from '../utils/url-state';
import { triggerDownload } from '../utils/table-export';
import { useBifrostTable } from './use-bifrost-table';
import type { UseBifrostTableResult } from './use-bifrost-table.types';

// React Native: `window` is the global object, with no `location`, `history`
// or `document`, and `navigator` has no `clipboard`.
beforeEach(() => vi.stubGlobal('window', globalThis));
afterEach(() => vi.unstubAllGlobals());

function renderDefaults(
  extra: Partial<Parameters<typeof useBifrostTable>[0]> = {},
): UseBifrostTableResult<Record<string, unknown>> {
  let table!: UseBifrostTableResult<Record<string, unknown>>;
  function Screen() {
    table = useBifrostTable({
      table: 'orders',
      columns: [
        { field: 'id', header: 'Order' },
        { field: 'status', header: 'Status' },
      ],
      ...extra,
    });
    return null;
  }
  renderToString(
    <QueryClientProvider client={new QueryClient()}>
      <BifrostProvider config={{ endpoint: 'http://app/graphql' }}>
        <Screen />
      </BifrostProvider>
    </QueryClientProvider>,
  );
  return table;
}

describe('a window with no location', () => {
  it('useBifrostTable renders with its defaults', () => {
    const table = renderDefaults();
    expect(table.pagination.page).toBe(0);
  });

  it('useBifrostTable renders with server grouping', () => {
    expect(() => renderDefaults({ serverGrouping: true })).not.toThrow();
  });

  it('reading gives no state and writing does nothing', () => {
    expect(readFromUrl('orders')).toEqual({});
    expect(() => {
      writeToUrl({ page: 2 }, 'orders');
      writeSearchToUrl('acme', 'orders');
      writeGroupingToUrl({ groupBy: 'status', groupSum: null }, 'orders');
    }).not.toThrow();
  });
});

describe('an export where no file can be written', () => {
  it.each(['exportCsv', 'exportExcel', 'exportJson'] as const)(
    '%s rejects instead of reporting rows it did not write',
    async (format) => {
      await expect(renderDefaults().export[format]()).rejects.toThrow(
        /no document/,
      );
    },
  );

  it('an all-pages export rejects before it reads any page', async () => {
    const fetch = vi.fn();
    vi.stubGlobal('fetch', fetch);
    await expect(renderDefaults().export.exportCsv(true)).rejects.toThrow(
      /no document/,
    );
    expect(fetch).not.toHaveBeenCalled();
  });

  it('copyToClipboard rejects when there is no clipboard', async () => {
    vi.stubGlobal('navigator', {});
    await expect(renderDefaults().export.copyToClipboard()).rejects.toThrow(
      /clipboard/,
    );
  });

  it('triggerDownload throws rather than do nothing', () => {
    expect(() => triggerDownload('a,b', 'a.csv', 'text/csv')).toThrow(
      /no document/,
    );
  });
});
