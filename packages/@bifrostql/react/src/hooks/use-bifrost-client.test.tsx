import { describe, it, expect, vi, afterEach } from 'vitest';
import { renderHook, waitFor, act } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { ReactNode } from 'react';
import { BifrostProvider } from '../components/bifrost-provider';
import type { BifrostConfig } from '../types';
import {
  BifrostGraphQLError,
  type BifrostTransport,
  type BifrostTransportRequest,
} from '../utils/graphql-client';
import { useBifrostClient } from './use-bifrost-client';
import { useBifrost } from './use-bifrost';

const V4 =
  /^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$/;
const UPDATE =
  'mutation Update($detail: Update_users) { users(update: $detail) }';

function setup(config: Partial<BifrostConfig> = {}) {
  const queryClient = new QueryClient({
    defaultOptions: { queries: { retry: false, gcTime: 0 } },
  });
  const full: BifrostConfig = { endpoint: 'http://h/graphql', ...config };
  const wrapper = ({ children }: { children: ReactNode }) => (
    <QueryClientProvider client={queryClient}>
      <BifrostProvider config={full}>{children}</BifrostProvider>
    </QueryClientProvider>
  );
  return { queryClient, wrapper };
}

/** A transport whose answers come from `answer`, recording each request. */
function recording(
  answer: (request: BifrostTransportRequest) => ReturnType<BifrostTransport>,
) {
  const requests: BifrostTransportRequest[] = [];
  const transport: BifrostTransport = (request) => {
    requests.push(request);
    return answer(request);
  };
  return {
    transport,
    requests,
    keys: () => requests.map((r) => r.headers['Idempotency-Key']),
  };
}

describe('useBifrostClient', () => {
  const originalFetch = globalThis.fetch;
  afterEach(() => {
    globalThis.fetch = originalFetch;
    vi.unstubAllGlobals();
    vi.restoreAllMocks();
  });

  it('throws outside a BifrostProvider', () => {
    const queryClient = new QueryClient();
    expect(() =>
      renderHook(() => useBifrostClient(), {
        wrapper: ({ children }) => (
          <QueryClientProvider client={queryClient}>
            {children}
          </QueryClientProvider>
        ),
      }),
    ).toThrow('useBifrostClient must be used within a BifrostProvider');
  });

  it('mutate passes its signal to the request', async () => {
    const t = recording(async () => ({ data: { users: 1 } }));
    const { wrapper } = setup({ transport: t.transport });
    const { result } = renderHook(() => useBifrostClient(), { wrapper });
    const { signal } = new AbortController();

    await result.current.mutate(UPDATE, { detail: { id: 1 } }, { signal });

    expect(t.requests[0].signal).toBe(signal);
  });

  it('query sends text, variables, signal and the config headers, and resolves data', async () => {
    const t = recording(async () => ({
      data: { users: { total: 0, data: [] } },
    }));
    const { wrapper } = setup({
      transport: t.transport,
      headers: { 'X-Tenant': 't1' },
      getToken: () => 'tok',
    });
    const { result } = renderHook(() => useBifrostClient(), { wrapper });
    const controller = new AbortController();

    const data = await result.current.query(
      'query($n: Int) { users }',
      { n: 1 },
      {
        signal: controller.signal,
      },
    );

    expect(data).toEqual({ users: { total: 0, data: [] } });
    expect(t.requests[0]).toMatchObject({
      query: 'query($n: Int) { users }',
      variables: { n: 1 },
      headers: { 'X-Tenant': 't1', Authorization: 'Bearer tok' },
    });
    expect(t.requests[0].signal).toBe(controller.signal);
    expect(t.requests[0].headers).not.toHaveProperty('Idempotency-Key');
  });

  it('query POSTs to the endpoint when no transport is set', async () => {
    globalThis.fetch = vi.fn().mockResolvedValue({
      ok: true,
      status: 200,
      statusText: 'OK',
      json: () => Promise.resolve({ data: { a: 1 } }),
    }) as unknown as typeof fetch;
    const { wrapper } = setup();
    const { result } = renderHook(() => useBifrostClient(), { wrapper });

    await expect(result.current.query('{ a }')).resolves.toEqual({ a: 1 });
    expect(
      (globalThis.fetch as ReturnType<typeof vi.fn>).mock.calls[0][0],
    ).toBe('http://h/graphql');
  });

  it('query rejects with the BifrostGraphQLError of an errors answer', async () => {
    const t = recording(async () => ({
      errors: [{ message: 'No.', extensions: { code: 'ACCESS_DENIED' } }],
    }));
    const { wrapper } = setup({ transport: t.transport });
    const { result } = renderHook(() => useBifrostClient(), { wrapper });

    const error = await result.current.query('{ a }').catch((e: unknown) => e);

    expect(error).toBeInstanceOf(BifrostGraphQLError);
    expect((error as BifrostGraphQLError).code).toBe('ACCESS_DENIED');
  });

  it('mutate sends a new Idempotency-Key with each answered call', async () => {
    const t = recording(async () => ({ data: { users: 1 } }));
    const { wrapper } = setup({ transport: t.transport });
    const { result } = renderHook(() => useBifrostClient(), { wrapper });

    await result.current.mutate(UPDATE, { detail: { id: 1, name: 'a' } });
    await result.current.mutate(UPDATE, { detail: { id: 1, name: 'a' } });

    const [first, second] = t.keys();
    expect(first).toMatch(/^[0-9a-f-]{36}$/);
    expect(second).toMatch(/^[0-9a-f-]{36}$/);
    expect(second).not.toBe(first);
  });

  it('mutate repeats the key of an unanswered call on its retry, then forgets it once answered', async () => {
    let call = 0;
    const t = recording(async () => {
      call += 1;
      if (call === 1) throw new TypeError('Failed to fetch');
      if (call === 2) return { status: 502, statusText: 'Bad Gateway' };
      return { data: { users: 1 } };
    });
    const { wrapper } = setup({ transport: t.transport });
    const { result } = renderHook(() => useBifrostClient(), { wrapper });
    const vars = { detail: { id: 1, name: 'a' } };

    await result.current.mutate(UPDATE, vars).catch(() => undefined);
    await result.current.mutate(UPDATE, vars).catch(() => undefined);
    await result.current.mutate(UPDATE, vars);
    await result.current.mutate(UPDATE, vars);

    const [first, second, third, fourth] = t.keys();
    expect(second).toBe(first);
    expect(third).toBe(first);
    expect(fourth).not.toBe(first);
  });

  it('mutate repeats the key of an aborted call, unless told to forget it', async () => {
    const t = recording(async ({ signal }) => {
      signal?.throwIfAborted();
      return { data: {} };
    });
    const { wrapper } = setup({ transport: t.transport });
    const { result } = renderHook(() => useBifrostClient(), { wrapper });
    const signal = AbortSignal.abort();
    const keysOf = async (options: { forgetWhenAborted?: boolean }) => {
      const from = t.requests.length;
      await expect(
        result.current.mutate(UPDATE, {}, { signal, ...options }),
      ).rejects.toMatchObject({ name: 'AbortError' });
      await result.current.mutate(UPDATE, {}, options);
      return t.keys().slice(from);
    };

    const [kept, repeated] = await keysOf({});
    expect(repeated).toBe(kept);
    const [aborted, next] = await keysOf({ forgetWhenAborted: true });
    expect(next).toMatch(V4);
    expect(next).not.toBe(aborted);
  });

  it('mutate does not repeat a key the server answered with errors', async () => {
    let call = 0;
    const t = recording(async () => {
      call += 1;
      return call === 1
        ? { errors: [{ message: 'No.', extensions: { code: 'CONFLICT' } }] }
        : { data: { users: 1 } };
    });
    const { wrapper } = setup({ transport: t.transport });
    const { result } = renderHook(() => useBifrostClient(), { wrapper });
    const vars = { detail: { id: 1, name: 'a' } };

    await result.current.mutate(UPDATE, vars).catch(() => undefined);
    await result.current.mutate(UPDATE, vars);

    const [first, second] = t.keys();
    expect(second).not.toBe(first);
  });

  it('mutate with other variables after an unanswered call sends a new key', async () => {
    let call = 0;
    const t = recording(async () => {
      call += 1;
      if (call === 1) throw new TypeError('Failed to fetch');
      return { data: { users: 1 } };
    });
    const { wrapper } = setup({ transport: t.transport });
    const { result } = renderHook(() => useBifrostClient(), { wrapper });

    await result.current
      .mutate(UPDATE, { detail: { id: 1, name: 'a' } })
      .catch(() => undefined);
    await result.current.mutate(UPDATE, { detail: { id: 2, name: 'b' } });

    const [first, second] = t.keys();
    expect(second).not.toBe(first);
  });

  it('mutate sends a v4 key on a non-secure origin, where crypto.randomUUID is missing', async () => {
    const real = globalThis.crypto;
    vi.stubGlobal('crypto', {
      getRandomValues: real.getRandomValues.bind(real),
    });
    const t = recording(async () => ({ data: { users: 1 } }));
    const { wrapper } = setup({ transport: t.transport });
    const { result } = renderHook(() => useBifrostClient(), { wrapper });

    await result.current.mutate(UPDATE, { detail: { id: 1 } });

    expect(t.keys()[0]).toMatch(V4);
  });

  it('mutate invalidates the named table after it succeeds', async () => {
    let reads = 0;
    const t = recording(async (request) => {
      if (request.query.startsWith('mutation')) return { data: { users: 1 } };
      reads += 1;
      return { data: { users: { total: 0, data: [] } } };
    });
    const { wrapper } = setup({ transport: t.transport });
    const { result } = renderHook(
      () => ({
        list: useBifrost('{ users { total data { id } } }'),
        client: useBifrostClient(),
      }),
      { wrapper },
    );
    await waitFor(() => expect(result.current.list.isSuccess).toBe(true));

    await act(async () => {
      await result.current.client.mutate(
        UPDATE,
        { detail: { id: 1 } },
        {
          invalidateQueries: ['users'],
        },
      );
    });

    await waitFor(() => expect(reads).toBe(2));
  });

  it('returns the same client across renders', () => {
    const t = recording(async () => ({ data: {} }));
    const { wrapper } = setup({ transport: t.transport });
    const { result, rerender } = renderHook(() => useBifrostClient(), {
      wrapper,
    });
    const first = result.current;

    rerender();

    expect(result.current).toBe(first);
  });
});
