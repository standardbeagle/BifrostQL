import { describe, it, expect, vi } from 'vitest';
import { renderHook, waitFor } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { ReactNode } from 'react';
import { BifrostProvider } from '../components/bifrost-provider';
import type { BifrostConfig } from '../types';
import type {
  BifrostTransport,
  BifrostTransportRequest,
} from '../utils/graphql-client';
import { BifrostAuthError } from '../utils/graphql-client';
import { useBifrost } from './use-bifrost';
import { useBifrostInfinite } from './use-bifrost-infinite';
import { useDbSchema } from './use-db-schema';
import { usePolicy } from './use-policy';

// An expired session is one event for the app, whatever the number of reads
// that ran into it and whatever the query client's retry setting.

function setup(
  config: Partial<BifrostConfig>,
  client = new QueryClient({
    defaultOptions: { queries: { retryDelay: 1, gcTime: 0 } },
  }),
) {
  return function Wrapper({ children }: { children: ReactNode }) {
    return (
      <QueryClientProvider client={client}>
        <BifrostProvider config={{ endpoint: 'http://app/graphql', ...config }}>
          {children}
        </BifrostProvider>
      </QueryClientProvider>
    );
  };
}

const refused = { status: 401, statusText: 'Unauthorized' };
const bearer = (request: BifrostTransportRequest) =>
  request.headers.Authorization ?? '';

describe('an expired session is not retried', () => {
  const reads: Array<[string, () => { isError: boolean; error: unknown }]> = [
    ['useBifrost', () => useBifrost('{ orders { id } }')],
    [
      'useBifrost with its own retry',
      () => useBifrost('{ orders { id } }', undefined, { retry: 2 }),
    ],
    [
      'useBifrostInfinite',
      () =>
        useBifrostInfinite('{ orders { id } }', () => ({}), {
          retryDelay: 1,
          initialPageParam: 0,
          getNextPageParam: () => undefined,
        }),
    ],
    ['usePolicy', () => usePolicy('orders')],
  ];

  it.each(reads)(
    '%s sends one request and reports the expiry once',
    async (_name, read) => {
      const transport = vi.fn<BifrostTransport>(async () => refused);
      const onSessionExpired = vi.fn();
      const { result } = renderHook(read, {
        wrapper: setup({ transport, onSessionExpired }),
      });
      await waitFor(() => expect(result.current.isError).toBe(true));
      expect(result.current.error).toBeInstanceOf(BifrostAuthError);
      expect(transport).toHaveBeenCalledTimes(1);
      expect(onSessionExpired).toHaveBeenCalledTimes(1);
    },
  );

  it('a policy read taken from the full model reports it once too', async () => {
    const transport = vi.fn<BifrostTransport>(async () => refused);
    const onSessionExpired = vi.fn();
    const { result } = renderHook(
      () => ({ model: useDbSchema(), policy: usePolicy('orders') }),
      { wrapper: setup({ transport, onSessionExpired }) },
    );
    await waitFor(() => expect(result.current.policy.isError).toBe(true));
    await waitFor(() => expect(result.current.model.isError).toBe(true));
    expect(onSessionExpired).toHaveBeenCalledTimes(1);
  });

  it('any other failure keeps the retries the query client has', async () => {
    const transport = vi.fn<BifrostTransport>(async () => ({ status: 503 }));
    const { result } = renderHook(() => useBifrost('{ orders { id } }'), {
      wrapper: setup({ transport }),
    });
    await waitFor(() => expect(result.current.isError).toBe(true));
    expect(transport).toHaveBeenCalledTimes(4);
  });

  it("the host's own retry function still decides the rest", async () => {
    const transport = vi.fn<BifrostTransport>(async () => ({ status: 503 }));
    const retry = vi.fn((count: number) => count < 1);
    const { result } = renderHook(() => useBifrost('{ orders { id } }'), {
      wrapper: setup(
        { transport },
        new QueryClient({
          defaultOptions: { queries: { retry, retryDelay: 1, gcTime: 0 } },
        }),
      ),
    });
    await waitFor(() => expect(result.current.isError).toBe(true));
    expect(transport).toHaveBeenCalledTimes(2);
    expect(retry).toHaveBeenCalledTimes(2);
  });
});

describe('reads that fail together share one refresh', () => {
  const useThree = () => [
    useBifrost('{ a { id } }'),
    useBifrost('{ b { id } }'),
    useBifrost('{ c { id } }'),
  ];

  it('three reads with an old token refresh it once and all answer', async () => {
    const transport = vi.fn<BifrostTransport>(async (request) =>
      bearer(request) === 'Bearer fresh' ? { data: { ok: true } } : refused,
    );
    const refreshToken = vi.fn(async () => 'fresh');
    const onSessionExpired = vi.fn();
    const { result } = renderHook(useThree, {
      wrapper: setup({
        transport,
        getToken: () => 'old',
        refreshToken,
        onSessionExpired,
      }),
    });
    await waitFor(() =>
      expect(result.current.every((read) => read.isSuccess)).toBe(true),
    );
    expect(refreshToken).toHaveBeenCalledTimes(1);
    expect(transport).toHaveBeenCalledTimes(6);
    expect(onSessionExpired).not.toHaveBeenCalled();
  });

  it('a read sent before the refresh and refused after it uses its token', async () => {
    let refuseLate!: () => void;
    const late = new Promise<typeof refused>((resolve) => {
      refuseLate = () => resolve(refused);
    });
    const transport = vi.fn<BifrostTransport>(async (request) => {
      if (bearer(request) === 'Bearer fresh') return { data: { ok: true } };
      return request.query.includes('b {') ? late : refused;
    });
    const refreshToken = vi.fn(async () => 'fresh');
    const { result } = renderHook(useThree, {
      wrapper: setup({ transport, getToken: () => 'old', refreshToken }),
    });
    await waitFor(() => expect(result.current[0].isSuccess).toBe(true));
    refuseLate();
    await waitFor(() => expect(result.current[1].isSuccess).toBe(true));
    expect(refreshToken).toHaveBeenCalledTimes(1);
  });

  it('a refresh that fails is reported once, and every read fails', async () => {
    const onSessionExpired = vi.fn();
    const refreshToken = vi.fn(async () => {
      throw new Error('login needed');
    });
    const { result } = renderHook(useThree, {
      wrapper: setup({
        transport: async () => refused,
        refreshToken,
        onSessionExpired,
      }),
    });
    await waitFor(() =>
      expect(result.current.every((read) => read.isError)).toBe(true),
    );
    expect(refreshToken).toHaveBeenCalledTimes(1);
    expect(onSessionExpired).toHaveBeenCalledTimes(1);
    for (const read of result.current) {
      expect(read.error).toBeInstanceOf(BifrostAuthError);
    }
  });

  it('a later expiry refreshes and reports again', async () => {
    const onSessionExpired = vi.fn();
    const refreshToken = vi.fn(async () => {
      throw new Error('login needed');
    });
    const { result } = renderHook(() => useBifrost('{ a { id } }'), {
      wrapper: setup({
        transport: async () => refused,
        refreshToken,
        onSessionExpired,
      }),
    });
    await waitFor(() => expect(result.current.isError).toBe(true));
    await result.current.refetch();
    expect(refreshToken).toHaveBeenCalledTimes(2);
    expect(onSessionExpired).toHaveBeenCalledTimes(2);
  });

  it('two providers never share a refresh, even over one config', async () => {
    // On a server one config object can serve requests of several users.
    const refreshToken = vi.fn(async () => 'fresh');
    const config = {
      endpoint: 'http://app/graphql',
      transport: async (request: BifrostTransportRequest) =>
        bearer(request) === 'Bearer fresh' ? { data: { ok: true } } : refused,
      refreshToken,
    };
    const a = renderHook(() => useBifrost('{ a { id } }'), {
      wrapper: setup(config),
    });
    const b = renderHook(() => useBifrost('{ a { id } }'), {
      wrapper: setup(config),
    });
    await waitFor(() => expect(a.result.current.isSuccess).toBe(true));
    await waitFor(() => expect(b.result.current.isSuccess).toBe(true));
    expect(refreshToken).toHaveBeenCalledTimes(2);
  });

  it('a request with another token does not take the refresh under way', async () => {
    let token = 'ann';
    let finish!: (fresh: string) => void;
    const refreshToken = vi
      .fn<() => Promise<string>>()
      .mockImplementationOnce(
        () => new Promise((resolve) => (finish = resolve)),
      )
      .mockImplementation(async () => 'bob-fresh');
    const transport = vi.fn<BifrostTransport>(async (request) =>
      bearer(request).endsWith('-fresh') ? { data: { ok: true } } : refused,
    );
    const { result, rerender } = renderHook(
      ({ bob }: { bob: boolean }) => [
        useBifrost('{ a { id } }'),
        useBifrost('{ b { id } }', undefined, { enabled: bob }),
      ],
      {
        initialProps: { bob: false },
        wrapper: setup({ transport, getToken: () => token, refreshToken }),
      },
    );
    await waitFor(() => expect(refreshToken).toHaveBeenCalledTimes(1));
    token = 'bob';
    rerender({ bob: true });
    await waitFor(() => expect(result.current[1].isSuccess).toBe(true));
    finish('ann-fresh');
    await waitFor(() => expect(result.current[0].isSuccess).toBe(true));
    const sentForB = transport.mock.calls
      .filter(([request]) => request.query.includes('b {'))
      .map(([request]) => bearer(request));
    expect(sentForB).toEqual(['Bearer bob', 'Bearer bob-fresh']);
  });
});
