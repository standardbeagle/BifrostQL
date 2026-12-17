/* eslint-disable react-hooks/rules-of-hooks -- the kit calls each spec's hook() inside its own harness component, so a hook called there is called from a component. */
// useTableEditing against models/table-editing.kdl: a column with an async validate, two rows, and the
// user opening, committing and cancelling cells while a validation is out.
import { vi } from 'vitest';
import { fileURLToPath } from 'node:url';
import { dirname, join } from 'node:path';
import {
  defineHookDriver,
  hookModel,
  type Kit,
} from '../../../../tools/statewalk-react-hooks/src/index.ts';
import { useTableEditing } from '../src/hooks/internal/use-table-editing';

vi.mock('react', async (importOriginal) =>
  (
    await import('../../../../tools/statewalk-react-hooks/src/react-instrument.ts')
  ).instrumentReact(await importOriginal()),
);

const here = dirname(fileURLToPath(import.meta.url));
const rows = [
  { id: 1, name: 'one' },
  { id: 2, name: 'two' },
];
const rowOf = (instance: string) => String(instance.replace(/\D/g, ''));

function pendingValidation(kit: Kit, rowKey: string) {
  return kit.requests
    .all()
    .find(
      (r) =>
        r.label === 'validate' &&
        r.status === 'pending' &&
        String((r.args[1] as { id: number }).id) === rowKey,
    );
}

hookModel(
  defineHookDriver({
    name: 'use-table-editing',
    setup: (kit) => ({
      validate: kit.deferred<[unknown, Record<string, unknown>], string | null>(
        'validate',
      ),
    }),
    hook: (_props, { setup }) =>
      useTableEditing({
        columns: [{ field: 'name', header: 'Name', validate: setup.validate }],
        editable: true,
        writable: () => true,
        data: rows,
        rowKey: 'id',
        autoSave: false,
        onRowUpdate: undefined,
        onBatchSave: undefined,
        refetch: () => {},
      }),
    actions: {
      start: ({ result, instance }) => {
        result!.startEditing(rowOf(instance), 'name');
      },
      commit: ({ result, instance }) => {
        // Not awaited: the commit is out until the validator answers.
        void result!.editing.commitCell();
        void instance;
      },
      cancel: ({ result }) => {
        result!.cancelEditing();
      },
      validated: ({ kit, instance }) => {
        const req = pendingValidation(kit, rowOf(instance));
        if (!req) return 'unsupported';
        kit.requests.resolve(req.n, null);
      },
    },
    observe: {
      Hook: ({ phase }) => ({ state: phase }),
      Cell: ({ phase, result, instance }) => ({
        state:
          phase === 'Mounted' && result?.editingCell?.rowKey === rowOf(instance)
            ? 'Editing'
            : 'Closed',
      }),
    },
  }),
  { model: join(here, 'table-editing.kdl') },
);
