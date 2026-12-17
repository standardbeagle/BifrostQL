// The TanStack-backed read hooks against models/query-key.kdl. Every request goes through the
// provider's transport, which the kit holds pending until the scenario answers it; "rerender" changes
// what the hook is asked for, the way a caller changes a filter.
import { createElement, type ReactNode } from 'react';
import { vi } from 'vitest';
import { fileURLToPath } from 'node:url';
import { dirname, join } from 'node:path';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import {
  defineHookDriver,
  hookModel,
} from '../../../../tools/statewalk-react-hooks/src/index.ts';
import { BifrostProvider } from '../src/components/bifrost-provider';
import type {
  BifrostTransport,
  BifrostTransportRequest,
} from '../src/utils/graphql-client';
import { useBifrost } from '../src/hooks/use-bifrost';
import { useBifrostInfinite } from '../src/hooks/use-bifrost-infinite';

vi.mock('react', async (importOriginal) =>
  (
    await import('../../../../tools/statewalk-react-hooks/src/react-instrument.ts')
  ).instrumentReact(await importOriginal()),
);

const model = join(dirname(fileURLToPath(import.meta.url)), 'query-key.kdl');
const QUERY =
  'query Rows($filter: String, $page: Int) { rows(filter: $filter, page: $page) { id } }';

interface Setup {
  transport: BifrostTransport;
}

/** The provider every read hook needs, with a transport each request of which is the kit's. */
function bifrostDriver<R>(
  name: string,
  hook: (filter: string) => R,
  shown: (result: R | undefined) => number | undefined,
  status: (result: R | undefined) => { loading: boolean; failed: boolean },
) {
  return defineHookDriver<{ filter: string }, R, Setup>({
    name,
    setup: (kit) => ({
      transport: kit.deferred<[BifrostTransportRequest]>('transport', {
        signal: (args) => (args[0] as BifrostTransportRequest).signal,
        respond: (req) => ({ data: { request: req.n } }),
      }) as unknown as BifrostTransport,
    }),
    wrapper: ({ setup }) => {
      const client = new QueryClient({
        defaultOptions: { queries: { retry: false, gcTime: Infinity } },
      });
      return ({ children }: { children: ReactNode }) =>
        createElement(
          QueryClientProvider,
          { client },
          createElement(
            BifrostProvider,
            {
              config: {
                endpoint: 'http://models.invalid/graphql',
                transport: setup.transport,
              },
              queryClient: client,
            },
            children,
          ),
        );
    },
    hook: ({ filter }) => hook(filter),
    // Mount reads filter "a"; each rerender asks for the next letter.
    props: (_args, prev) => ({
      filter: prev ? String.fromCharCode(prev.filter.charCodeAt(0) + 1) : 'a',
    }),
    observe: ({ phase, result }) => {
      const n = shown(result);
      const s = status(result);
      return {
        state: phase,
        shown: n ?? null,
        fields: {
          shown: n ? `r${n}` : 'none',
          loading: s.loading ? 1 : 0,
          failed: s.failed ? 1 : 0,
        },
      };
    },
  });
}

hookModel(
  bifrostDriver(
    'use-bifrost',
    (filter) => useBifrost<{ request: number }>(QUERY, { filter }),
    (r) => r?.data?.request,
    (r) => ({
      loading: r?.status === 'pending',
      failed: r?.status === 'error',
    }),
  ),
  { model, name: "useBifrost shows the current variables' answer" },
);

hookModel(
  bifrostDriver(
    'use-bifrost-infinite',
    (filter) =>
      useBifrostInfinite<{ request: number }, number>(
        QUERY,
        (page) => ({ filter, page }),
        {
          initialPageParam: 0,
          getNextPageParam: () => null,
          retry: false,
        },
      ),
    (r) => r?.data?.pages[0]?.request,
    (r) => ({
      loading: r?.status === 'pending',
      failed: r?.status === 'error',
    }),
  ),
  { model, name: "useBifrostInfinite shows the current variables' pages" },
);
