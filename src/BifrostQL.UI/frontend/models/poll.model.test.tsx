// @vitest-environment jsdom
// The polling hooks against models/poll.kdl. The check is the kit's deferred; the interval is the
// fake clock (clock to="interval").
import { vi } from 'vitest';
import { fileURLToPath } from 'node:url';
import { dirname, join } from 'node:path';
import { defineHookDriver, type Kit } from '../../../../tools/statewalk-react-hooks/src/index.ts';
import { useHealthCheck } from '../src/hooks/useHealthCheck';
import { usePolling } from '../src/dba/usePolling';

import { modelTest } from './support';

vi.mock('react', async (importOriginal) =>
  (await import('../../../../tools/statewalk-react-hooks/src/react-instrument.ts')).instrumentReact(await importOriginal()));

const outside = vi.hoisted(() => ({ health: (() => Promise.reject(new Error('unset'))) as () => Promise<unknown> }));
vi.mock('../src/lib/health', async (orig) => ({ ...(await orig<object>()), fetchHealth: () => outside.health() }));

const model = join(dirname(fileURLToPath(import.meta.url)), 'poll.kdl');

/** A poller is Waiting when no check is out, Out1 when one is. */
function observe(kit: Kit, phase: string, lateCalls: number) {
  if (phase !== 'Mounted') return { state: phase, fields: { lateCalls } };
  const out = kit.requests.inFlight() > 0;
  return { state: out ? 'Out1' : 'Waiting', fields: { lateCalls } };
}

modelTest(
  defineHookDriver({
    name: 'use-health-check',
    clock: { interval: 5000 },
    setup: (kit: Kit) => {
      outside.health = kit.deferred('health', { respond: () => ({ connected: true }) });
      const calls = { late: 0 };
      const count = () => { if (!kit.isMounted) calls.late++; };
      return { calls, setErrorMessage: count, setConnectionState: count, onServerUnbound: count };
    },
    hook: (_p, { setup }) => useHealthCheck(setup.setErrorMessage, setup.setConnectionState, setup.onServerUnbound),
    observe: ({ kit, phase, setup }) => observe(kit, phase, setup.calls.late),
  }),
  { model, name: 'useHealthCheck checks one at a time and stops at unmount' },
);

modelTest(
  defineHookDriver({
    name: 'use-polling',
    // After a failure usePolling backs off; a tick as long as its longest backoff always reaches the next check.
    clock: { interval: 30_000 },
    setup: (kit: Kit) => ({ tick: kit.deferred<[AbortSignal], void>('tick', { signal: (a) => a[0] as AbortSignal }) }),
    hook: (_p, { setup }) => usePolling(setup.tick, { intervalMs: 2000 }),
    observe: ({ kit, phase }) => observe(kit, phase, 0),
  }),
  { model, name: 'usePolling ticks one at a time and stops at unmount' },
);
