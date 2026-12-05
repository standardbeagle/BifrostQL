import { describe, it, expect, vi, afterEach } from 'vitest';
import { renderHook, act } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { ReactNode } from 'react';
import { BifrostProvider } from '../components/bifrost-provider';
import { BifrostGraphQLError } from '../utils/graphql-client';
import type { DeltaDocument } from '../utils/mutation-builder';
import { useBifrostDelta } from './use-bifrost-delta';
import wireContract from './__fixtures__/delta-wire-contract.json';

const endpoint = 'http://localhost:5000/graphql';
const { table, primaryKeys } = wireContract;

function jsonResponse(response: unknown, ok = true, status = 200) {
  return {
    ok,
    status,
    statusText: ok ? 'OK' : 'Bad Gateway',
    json: () => Promise.resolve(response),
  };
}

/**
 * The network is the only thing mocked. Bodies and replies come from
 * delta-wire-contract.json, which ReactDeltaWireContractTests runs against a
 * real server.
 */
function mockFetch(...replies: Array<() => unknown>) {
  let call = 0;
  const fetchMock = vi.fn().mockImplementation(() => {
    const reply = replies[Math.min(call, replies.length - 1)];
    call++;
    return Promise.resolve(reply());
  });
  globalThis.fetch = fetchMock;
  return fetchMock;
}

function sentBodies(fetchMock: ReturnType<typeof vi.fn>) {
  return fetchMock.mock.calls.map((call: unknown[]) =>
    JSON.parse((call[1] as RequestInit).body as string),
  );
}

function sentKeys(fetchMock: ReturnType<typeof vi.fn>): string[] {
  return fetchMock.mock.calls.map(
    (call: unknown[]) =>
      (call[1] as { headers: Record<string, string> }).headers[
        'Idempotency-Key'
      ],
  );
}

function setup(
  queryClient = new QueryClient({
    defaultOptions: {
      queries: { retry: false, gcTime: Infinity },
      mutations: { retry: false },
    },
  }),
) {
  function Wrapper({ children }: { children: ReactNode }) {
    return (
      <QueryClientProvider client={queryClient}>
        <BifrostProvider config={{ endpoint }}>{children}</BifrostProvider>
      </QueryClientProvider>
    );
  }
  const { result } = renderHook(() => useBifrostDelta(table, { primaryKeys }), {
    wrapper: Wrapper,
  });
  return { result, queryClient };
}

async function settle(promise: Promise<unknown>) {
  let outcome: unknown;
  await act(async () => {
    outcome = await promise.catch((error: unknown) => error);
  });
  return outcome;
}

describe('useBifrostDelta', () => {
  const originalFetch = globalThis.fetch;
  afterEach(() => {
    globalThis.fetch = originalFetch;
    vi.restoreAllMocks();
  });

  it('sends the mixed composite-key delta as the wire contract says', async () => {
    const { delta, request, reply } = wireContract.mixed;
    const fetchMock = mockFetch(() => jsonResponse(reply));
    const { result } = setup();

    const data = await settle(result.current.mutateAsync(delta));

    expect(sentBodies(fetchMock)).toEqual([request]);
    expect(data).toEqual({ lines: 3 });
  });

  it("hands the server's refusal code from the wire contract to the caller", async () => {
    const { delta, request, reply } = wireContract.failing;
    const fetchMock = mockFetch(() => jsonResponse(reply));
    const { result } = setup();

    const error = await settle(result.current.mutateAsync(delta));

    expect(sentBodies(fetchMock)).toEqual([request]);
    expect(error).toBeInstanceOf(BifrostGraphQLError);
    expect(error).toMatchObject({ code: 'CONFLICT', errors: reply.errors });
  });

  it('sends an Idempotency-Key, repeats it on a retry of an unanswered call, and draws a new one after an answer', async () => {
    const { delta, reply } = wireContract.mixed;
    const fetchMock = mockFetch(
      () => jsonResponse({}, false, 502),
      () => jsonResponse(reply),
    );
    const { result } = setup();

    await settle(result.current.mutateAsync(delta));
    await settle(result.current.mutateAsync(delta));
    await settle(result.current.mutateAsync(delta));

    const [first, retry, next] = sentKeys(fetchMock);
    expect(first).toMatch(/^[0-9a-f-]{36}$/);
    expect(retry).toBe(first);
    expect(next).toMatch(/^[0-9a-f-]{36}$/);
    expect(next).not.toBe(first);
  });

  it("invalidates its scope's data queries by default, never another endpoint's or a schema read", async () => {
    // A table name in invalidateQueries reaches every data query in the provider's scope,
    // since a query on another table can show this one through a relationship field
    // (the core client's invalidation rule). Schema-only reads and other endpoints stay.
    const { delta, reply } = wireContract.mixed;
    mockFetch(() => jsonResponse(reply));
    const { result, queryClient } = setup();
    const linesKey = ['bifrost', endpoint, '{ lines { data { note } } }'];
    const ordersKey = [
      'bifrost',
      endpoint,
      '{ orders { data { id lines { note } } } }',
    ];
    const schemaKey = ['bifrost', endpoint, '{ _dbSchema { graphQlName } }'];
    const otherEndpointKey = [
      'bifrost',
      'http://other.example/graphql',
      '{ lines { data { note } } }',
    ];
    for (const key of [linesKey, ordersKey, schemaKey, otherEndpointKey])
      queryClient.setQueryData(key, {});

    await settle(result.current.mutateAsync(delta));

    expect(queryClient.getQueryState(linesKey)?.isInvalidated).toBe(true);
    expect(queryClient.getQueryState(ordersKey)?.isInvalidated).toBe(true);
    expect(queryClient.getQueryState(schemaKey)?.isInvalidated).toBe(false);
    expect(queryClient.getQueryState(otherEndpointKey)?.isInvalidated).toBe(
      false,
    );
  });

  it('never sends a row missing a composite-key column', async () => {
    const fetchMock = mockFetch(() => jsonResponse({ data: { lines: 1 } }));
    const { result } = setup();
    const partial: DeltaDocument = { deleted: [{ order_id: 1 }] };

    const error = await settle(result.current.mutateAsync(partial));

    expect(error).toBeInstanceOf(Error);
    expect((error as Error).message).toBe(
      "Delta row deleted[0] is missing primary-key column 'line_no'.",
    );
    expect(() => result.current.mutate(partial)).toThrow(/line_no/);
    expect(fetchMock).not.toHaveBeenCalled();
  });

  it('throws when used outside BifrostProvider', () => {
    const queryClient = new QueryClient();
    expect(() =>
      renderHook(() => useBifrostDelta(table, { primaryKeys }), {
        wrapper: ({ children }: { children: ReactNode }) => (
          <QueryClientProvider client={queryClient}>
            {children}
          </QueryClientProvider>
        ),
      }),
    ).toThrow('useBifrostDelta must be used within a BifrostProvider');
  });
});
