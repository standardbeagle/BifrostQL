/* eslint-disable react-hooks/rules-of-hooks -- the kit calls each spec's hook() inside its own harness component, so a hook called there is called from a component. */
// useTableExport's all-pages export against models/table-export.kdl: the page read is the kit's
// request, so the table can unmount while it is out.
import { vi } from 'vitest';
import { fileURLToPath } from 'node:url';
import { dirname, join } from 'node:path';
import {
  defineHookDriver,
  hookModel,
} from '../../../../tools/statewalk-react-hooks/src/index.ts';
import { useTableExport } from '../src/hooks/internal/use-table-export';

vi.mock('react', async (importOriginal) =>
  (
    await import('../../../../tools/statewalk-react-hooks/src/react-instrument.ts')
  ).instrumentReact(await importOriginal()),
);

// A download is a file the user sees appear; count them instead of touching the DOM.
const downloads = vi.hoisted(() => ({ count: 0 }));
vi.mock('../src/utils/table-export', async (importOriginal) => ({
  ...(await importOriginal<typeof import('../src/utils/table-export')>()),
  triggerDownload: () => {
    downloads.count++;
  },
}));

const model = join(dirname(fileURLToPath(import.meta.url)), 'table-export.kdl');
const columns = [{ field: 'id', header: 'Id' }];

hookModel(
  defineHookDriver({
    name: 'use-table-export',
    setup: (kit) => {
      downloads.count = 0;
      return {
        fetchAll: kit.deferred<
          [AbortSignal?],
          { rows: Record<string, unknown>[]; truncated: boolean }
        >('fetchAll', {
          signal: (args) => args[0] as AbortSignal | undefined,
          respond: () => ({ rows: [{ id: 1 }, { id: 2 }], truncated: false }),
        }),
      };
    },
    hook: (_props, { setup }) =>
      useTableExport({
        columnOrder: ['id'],
        visibleColumns: ['id'],
        columns,
        data: [{ id: 1 }],
        exportConfig: undefined,
        table: 'orders',
        fetchAll: setup.fetchAll as never,
      }),
    actions: {
      export_all: ({ result }) => {
        // The click's promise: not awaited, so the read stays out.
        void result!.exportCsv(true).catch(() => {});
      },
    },
    observe: {
      Hook: ({ phase }) => ({
        state: phase === 'Mounted' ? 'Idle' : phase,
        fields: { downloads: downloads.count },
      }),
    },
  }),
  { model },
);
