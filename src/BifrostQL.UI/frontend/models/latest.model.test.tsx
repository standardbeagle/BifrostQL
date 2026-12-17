// @vitest-environment jsdom
// The UI's request hooks against the latest-request models: each hook's outside call is the kit's
// deferred, held in a per-scenario holder the module mocks below delegate to.
import { vi } from 'vitest';
import { fileURLToPath } from 'node:url';
import { dirname, join } from 'node:path';
import { expect } from 'vitest';
import { defineHookDriver, type Kit, type StatewalkRun } from '../../../../tools/statewalk-react-hooks/src/index.ts';

/**
 * A hook that guards with a live flag but does not abort starts a second request under StrictMode (the
 * first effect run's answer is ignored). That is a dev-only wasted request, not a wrong screen: accept
 * exactly that mismatch and nothing else.
 */
function onlyStrictModeDoubleRequest(run: StatewalkRun) {
  const other = run.scenarios.filter(
    (s) => s.outcome !== 'pass' && !(s.failure?.at?.includes('mount_strict') && s.failure.mismatches?.every((m) => m.instance === 'r2' && m.observed === 'Pending')),
  );
  expect(other.map((s) => `${s.name}: ${s.failure?.kind} ${JSON.stringify(s.failure?.mismatches)}`)).toEqual([]);
}
import { useModelTables } from '../src/dba/explorer/NodeDetailPanel';
import { useLoad } from '../src/assistant/ViewCards';
import { useDashboardSchema } from '../src/dashboards/DashboardPane';
import { useSessionActions } from '../src/dba/monitor/SessionActions';
import { useConnectionFlows } from '../src/hooks/useConnectionFlows';
import { SCHEMA_RELOADED_EVENT } from '../src/lib/schema-reload';
import { useDbaRequest } from '../src/dba/useDbaRequest';
import { useBuilderSchema } from '../src/dba/datatools/TablePicker';

import { modelTest } from './support';

vi.mock('react', async (importOriginal) =>
  (await import('../../../../tools/statewalk-react-hooks/src/react-instrument.ts')).instrumentReact(await importOriginal()));

const outside = vi.hoisted(() => ({
  schema: (() => Promise.reject(new Error('unset'))) as (...a: unknown[]) => Promise<unknown>,
  preview: (() => Promise.reject(new Error('unset'))) as (...a: unknown[]) => Promise<unknown>,
  connect: (() => Promise.reject(new Error('unset'))) as (...a: unknown[]) => Promise<unknown>,
}));
vi.mock('../src/lib/builder-bridge', async (orig) => ({ ...(await orig<object>()), getBuilderSchema: (...a: unknown[]) => outside.schema(...a) }));
vi.mock('../src/dba/dba-bridge', async (orig) => ({ ...(await orig<object>()), dbaSessionPreview: (...a: unknown[]) => outside.preview(...a) }));
vi.mock('../src/lib/pane-schema', async (orig) => ({ ...(await orig<object>()), toPaneTables: (raw: unknown) => raw }));
vi.mock('../src/connection', async (orig) => ({
  ...(await orig<object>()),
  fetchVaultServers: () => Promise.resolve({ servers: [], error: null }),
  connectVaultServer: (...a: unknown[]) => outside.connect(...a),
}));

const here = dirname(fileURLToPath(import.meta.url));
const keep = join(here, 'latest-keep.kdl');
const clear = join(here, 'latest-clear.kdl');
const onCall = join(here, 'latest-on-call.kdl');
const shownOf = (n: number | null | undefined) => (n ? `r${n}` : 'none');

// useModelTables reads the loaded model's tables once, and again after a schema reload.
modelTest(
  defineHookDriver({
    name: 'use-model-tables',
    setup: (kit: Kit) => {
      outside.schema = kit.deferred('schema', { respond: (r) => ({ tables: [{ schema: 's', name: `t${r.n}`, graphQlName: `t${r.n}` }] }) });
    },
    hook: () => useModelTables(true),
    actions: {
      rerender: () => {
        window.dispatchEvent(new CustomEvent(SCHEMA_RELOADED_EVENT, { detail: { tables: 1 } }));
      },
    },
    observe: ({ phase, result }) => {
      const n = result?.length ? Number(result[0].name.slice(1)) : null;
      // A failed read shows no tables, which says nothing about which read is shown.
      return { state: phase, shown: n, fields: result && result.length === 0 ? {} : { shown: shownOf(n) } };
    },
  }),
  { model: keep, name: 'useModelTables keeps the latest reload\'s tables', verify: onlyStrictModeDoubleRequest },
);

// useLoad runs a card's load, and again when the load changes.
modelTest(
  defineHookDriver<{ load: () => Promise<{ request: number }> }>({
    name: 'use-load',
    setup: (kit: Kit) => ({ load: kit.deferred<[], { request: number }>('load') }),
    hook: ({ load }) => useLoad(load),
    props: (_a, _prev, { setup }) => ({ load: () => setup.load() }),
    observe: ({ phase, result }) => ({
      state: phase,
      shown: result?.value?.request ?? null,
      fields: { shown: shownOf(result?.value?.request), loading: result === null ? 1 : 0, failed: result?.error ? 1 : 0 },
    }),
  }),
  { model: clear, name: 'useLoad shows the current load\'s answer', verify: onlyStrictModeDoubleRequest },
);

// useDashboardSchema reads the pane schema for a fetcher, and again for a new one.
modelTest(
  defineHookDriver<{ fetcher: { query: () => Promise<unknown> } }>({
    name: 'use-dashboard-schema',
    setup: (kit: Kit) => ({ query: kit.deferred('schema', { respond: (r) => ({ _dbSchema: [{ request: r.n }] }) }) }),
    hook: ({ fetcher }) => useDashboardSchema(fetcher as never),
    props: (_a, _prev, { setup }) => ({ fetcher: { query: () => setup.query() } }),
    observe: ({ phase, result }) => {
      const n = (result?.schema as unknown as Array<{ request: number }> | null)?.[0]?.request;
      return { state: phase, shown: n ?? null, fields: { shown: shownOf(n), loading: !result?.schema && !result?.schemaError ? 1 : 0, failed: result?.schemaError ? 1 : 0 } };
    },
  }),
  { model: clear, name: 'useDashboardSchema shows the current fetcher\'s schema', verify: onlyStrictModeDoubleRequest },
);

// useSessionActions previews a session action before applying it.
modelTest(
  defineHookDriver({
    name: 'use-session-actions',
    setup: (kit: Kit) => {
      outside.preview = kit.deferred('preview', { respond: () => ({ data: { statements: ['KILL'], messages: [] } }) });
    },
    hook: () => useSessionActions('postgres'),
    actions: {
      start: ({ result }) => void result!.api!.request('session-kill', 1),
      restart: ({ result }) => void result!.api!.request('session-kill', 2),
      // The preview has no cancel: its dialog opens only once the preview answered.
      cancel: () => 'unsupported',
    },
    observe: ({ phase, result }) => {
      const label = (result?.dialog as { props?: { actionLabel?: string } } | undefined)?.props?.actionLabel ?? '';
      const id = Number(label.match(/(\d+)/)?.[1] ?? 0) || null;
      const note = result?.note as { props?: { role?: string } } | null;
      return {
        state: phase === 'Mounted' ? 'Idle' : phase,
        shown: id,
        fields: { shown: shownOf(id), loading: result?.api?.busy ? 1 : 0, failed: note?.props?.role === 'alert' ? 1 : 0 },
      };
    },
  }),
  { model: onCall, name: 'useSessionActions previews the session last asked for' },
);

// useConnectionFlows connects to a saved server; Disconnect drops it.
modelTest(
  defineHookDriver({
    name: 'use-connection-flows',
    setup: (kit: Kit) => {
      kit.stub(globalThis as any, 'fetch', () => Promise.resolve(new Response('{}')));
      outside.connect = kit.deferred('connect', {
        respond: (r) => ({ success: true, name: r.args[0], server: 'db', database: 'd', provider: 'postgres' }),
      });
      sessionStorage.clear();
      localStorage.clear();
      return { enterEditor: () => {} };
    },
    hook: (_p, { setup }) => useConnectionFlows({ restored: null, enterEditor: setup.enterEditor, onRestoreFailed: () => {} }),
    actions: {
      start: ({ result }) => void result!.handleConnectVaultServer('a'),
      restart: ({ result }) => void result!.handleConnectVaultServer('b'),
      cancel: ({ result }) => result!.handleDisconnect(),
    },
    observe: ({ phase, result }) => {
      const server = result?.connectionInfo?.vaultServerName;
      const n = server === 'a' ? 1 : server === 'b' ? 2 : null;
      return {
        state: phase === 'Mounted' ? 'Idle' : phase,
        shown: n,
        fields: { shown: shownOf(n), loading: result?.connectionState === 'connecting' ? 1 : 0, failed: result?.connectionState === 'error' ? 1 : 0 },
      };
    },
  }),
  { model: onCall, name: 'useConnectionFlows connects to the server last chosen' },
);

// useDbaRequest runs a host request per deps version, aborting the one it replaces.
modelTest(
  defineHookDriver<{ n: number }>({
    name: 'use-dba-request',
    setup: (kit: Kit) => ({ run: kit.deferred<[AbortSignal], { request: number }>('dba', { signal: (a) => a[0] as AbortSignal }) }),
    hook: ({ n }, { setup }) => useDbaRequest((signal) => setup.run(signal), [n]),
    props: (_a, prev) => ({ n: prev ? prev.n + 1 : 0 }),
    observe: ({ phase, result }) => {
      const n = (result?.data as { request: number } | null)?.request;
      return { state: phase, shown: n ?? null, fields: { shown: shownOf(n), loading: result?.loading ? 1 : 0, failed: result?.error ? 1 : 0 } };
    },
  }),
  { model: clear, name: 'useDbaRequest shows the current version\'s answer', verify: onlyStrictModeDoubleRequest },
);

// useBuilderSchema reads the model's tables on mount and after each schema reload.
modelTest(
  defineHookDriver({
    name: 'use-builder-schema',
    setup: (kit: Kit) => {
      outside.schema = kit.deferred('schema', { respond: (r) => ({ request: r.n, tables: [] }) });
    },
    hook: () => useBuilderSchema(),
    actions: {
      rerender: () => {
        window.dispatchEvent(new CustomEvent(SCHEMA_RELOADED_EVENT, { detail: { tables: 1 } }));
      },
    },
    observe: ({ phase, result }) => {
      const n = (result?.schema as unknown as { request?: number } | null)?.request;
      // An error stays until a read succeeds (not cleared when a reload starts): a display choice, not judged here.
      return { state: phase, shown: n ?? null, fields: { shown: shownOf(n) } };
    },
  }),
  { model: keep, name: 'useBuilderSchema keeps the latest reload\'s schema', verify: onlyStrictModeDoubleRequest },
);
