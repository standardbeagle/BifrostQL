/* eslint-disable react-hooks/rules-of-hooks -- the kit calls each spec's hook() inside its own harness component, so a hook called there is called from a component. */
// useBifrostSubscription against models/subscription.kdl, over a fake WebSocket whose server side the
// scenario drives: acknowledge, send data, drop after acknowledging, or fail before.
import { createElement, type ReactNode } from 'react';
import { vi } from 'vitest';
import { fileURLToPath } from 'node:url';
import { dirname, join } from 'node:path';
import {
  defineHookDriver,
  hookModel,
  type Kit,
} from '../../../../tools/statewalk-react-hooks/src/index.ts';
import { BifrostProvider } from '../src/components/bifrost-provider';
import { useBifrostSubscription } from '../src/hooks/use-bifrost-subscription';

vi.mock('react', async (importOriginal) =>
  (
    await import('../../../../tools/statewalk-react-hooks/src/react-instrument.ts')
  ).instrumentReact(await importOriginal()),
);

const model = join(dirname(fileURLToPath(import.meta.url)), 'subscription.kdl');
const RECONNECT_MS = 1000;

/** A WebSocket the scenario plays the server for. */
class FakeSocket {
  static CONNECTING = 0;
  static OPEN = 1;
  static CLOSING = 2;
  static CLOSED = 3;
  readyState = FakeSocket.CONNECTING;
  onopen: (() => void) | null = null;
  onmessage: ((e: { data: string }) => void) | null = null;
  onerror: (() => void) | null = null;
  onclose: (() => void) | null = null;
  acked = false;
  dropped = false;
  failed = false;
  closedByClient = false;
  closedStep = -1;
  constructor(
    public readonly url: string,
    readonly step: number,
  ) {}
  send() {}
  close() {
    this.closedByClient = true;
    this.readyState = FakeSocket.CLOSED;
  }
}

interface Setup {
  sockets: FakeSocket[];
}

/** Sockets the hook opened and closed again in the same step (a StrictMode remount) get no number. */
function socket(setup: Setup, instance: string): FakeSocket | undefined {
  const live = setup.sockets.filter(
    (s) => !(s.closedByClient && s.closedStep === s.step && !s.acked),
  );
  return live[Number(instance.replace(/\D/g, '')) - 1];
}

function socketState(s: FakeSocket | undefined): string {
  if (!s) return 'None';
  if (s.closedByClient) return 'Closed';
  if (s.failed) return 'Failed';
  if (s.dropped) return 'Dropped';
  return s.acked ? 'Live' : 'Connecting';
}

hookModel(
  defineHookDriver<
    { topic: string },
    ReturnType<typeof useBifrostSubscription<{ conn: string }>>,
    Setup
  >({
    name: 'use-bifrost-subscription',
    setup: (kit: Kit) => {
      const setup: Setup = { sockets: [] };
      class Socket extends FakeSocket {
        constructor(url: string) {
          super(url, kit.step);
          setup.sockets.push(this);
        }
        close() {
          super.close();
          this.closedStep = kit.step;
        }
      }
      kit.stub(
        globalThis as unknown as { WebSocket: unknown },
        'WebSocket',
        Socket,
      );
      return setup;
    },
    wrapper:
      () =>
      ({ children }: { children: ReactNode }) =>
        createElement(
          BifrostProvider,
          { config: { endpoint: 'http://models.invalid/graphql' } },
          children,
        ),
    hook: ({ topic }) =>
      useBifrostSubscription<{ conn: string }>({
        subscription:
          'subscription Changes($topic: String) { changes(topic: $topic) { id } }',
        variables: { topic },
        transport: 'websocket',
        reconnectBaseDelay: RECONNECT_MS,
      }),
    props: (_args, prev) => ({ topic: prev ? `${prev.topic}+` : 'orders' }),
    actions: {
      ack: ({ setup, instance }) => {
        const s = socket(setup, instance);
        if (!s) return 'unsupported';
        s.readyState = FakeSocket.OPEN;
        s.onopen?.();
        s.acked = true;
        s.onmessage?.({ data: JSON.stringify({ type: 'connection_ack' }) });
      },
      message: ({ setup, instance }) => {
        const s = socket(setup, instance);
        if (!s) return 'unsupported';
        s.onmessage?.({
          data: JSON.stringify({
            type: 'next',
            id: '1',
            payload: { data: { conn: instance } },
          }),
        });
      },
      drop: ({ setup, instance }) => {
        const s = socket(setup, instance);
        if (!s) return 'unsupported';
        s.dropped = true;
        s.readyState = FakeSocket.CLOSED;
        s.onclose?.();
      },
      fail: ({ setup, instance }) => {
        const s = socket(setup, instance);
        if (!s) return 'unsupported';
        s.failed = true;
        s.readyState = FakeSocket.CLOSED;
        s.onerror?.();
        s.onclose?.();
      },
      reconnect: () => {
        vi.advanceTimersByTime(RECONNECT_MS);
      },
    },
    observe: {
      Hook: ({ phase, result, setup }) => ({
        state: phase,
        fields: {
          shown: result?.data?.conn ?? 'none',
          connected: result?.connectionState === 'connected' ? 1 : 0,
          // A socket the hook left open is a leak like a timer is.
          openSockets: setup.sockets.filter(
            (s) => !s.closedByClient && !s.dropped && !s.failed,
          ).length,
        },
      }),
      Conn: ({ setup, instance }) => ({
        state: socketState(socket(setup, instance)),
      }),
    },
  }),
  { model },
);
