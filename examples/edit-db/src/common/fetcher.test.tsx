import { describe, it, expect, vi, afterEach } from 'vitest';
import { renderHook } from '@testing-library/react';
import { HttpGraphQLFetcher, GraphQLRequestError, useFetcher } from './fetcher';

// Pins the editor's built-in HTTP fetcher: what it sends, what it resolves with,
// and how each failure reaches the caller (message text, error type, `errors`,
// partial `data`). The data layer's move onto @bifrostql/react changes some of
// these on purpose; each change shows up here as an edited expectation.

type FetchArgs = [string, RequestInit];

function stubFetch(response: { ok?: boolean; status?: number; statusText?: string; body?: unknown }) {
    const fetchMock = vi.fn(async (..._args: FetchArgs) => ({
        ok: response.ok ?? true,
        status: response.status ?? 200,
        statusText: response.statusText ?? 'OK',
        json: async () => response.body,
    }));
    vi.stubGlobal('fetch', fetchMock);
    return fetchMock;
}

function sentBody(fetchMock: ReturnType<typeof stubFetch>): Record<string, unknown> {
    const init = fetchMock.mock.calls[0][1];
    return JSON.parse(String(init.body));
}

afterEach(() => {
    vi.unstubAllGlobals();
});

describe('HttpGraphQLFetcher', () => {
    it('POSTs the query and variables as JSON to the uri and resolves with data', async () => {
        const fetchMock = stubFetch({ body: { data: { users: { total: 1 } } } });
        const controller = new AbortController();

        const data = await new HttpGraphQLFetcher('/graphql').query(
            'query Q($id: Int) { users { total } }',
            { id: 7 },
            { signal: controller.signal },
        );

        expect(data).toEqual({ users: { total: 1 } });
        expect(fetchMock).toHaveBeenCalledTimes(1);
        const [url, init] = fetchMock.mock.calls[0];
        expect(url).toBe('/graphql');
        expect(init.method).toBe('POST');
        expect((init.headers as Record<string, string>)['Content-Type']).toBe('application/json');
        expect(init.signal).toBe(controller.signal);
        expect(sentBody(fetchMock)).toEqual({ query: 'query Q($id: Int) { users { total } }', variables: { id: 7 } });
    });

    it('sends an empty variables object as {}', async () => {
        const fetchMock = stubFetch({ body: { data: { ok: true } } });
        await new HttpGraphQLFetcher('/graphql').query('{ ok }', {});
        expect(sentBody(fetchMock)).toEqual({ query: '{ ok }', variables: {} });
    });

    it('keeps a BigInt key sent as a decimal string exact on the wire', async () => {
        const fetchMock = stubFetch({ body: { data: { ok: true } } });
        await new HttpGraphQLFetcher('/graphql').query('{ ok }', { id: '9007199254740993' });
        expect(String(fetchMock.mock.calls[0][1].body)).toContain('"9007199254740993"');
    });

    it('rejects a GraphQL errors answer with GraphQLRequestError carrying errors and partial data', async () => {
        const errors = [
            { message: 'first refusal', extensions: { code: 'CONFLICT' } },
            { message: 'second refusal' },
        ];
        stubFetch({ body: { data: { users: null, orders: { total: 2 } }, errors } });

        const error = await new HttpGraphQLFetcher('/graphql').query('{ users { total } }').catch((e: unknown) => e);

        expect(error).toBeInstanceOf(GraphQLRequestError);
        expect(error).toBeInstanceOf(Error);
        const gql = error as GraphQLRequestError;
        expect(gql.name).toBe('GraphQLRequestError');
        expect(gql.message).toBe('first refusal; second refusal');
        expect(gql.errors).toEqual(errors);
        expect(gql.data).toEqual({ users: null, orders: { total: 2 } });
    });

    it('resolves with data when the errors list is empty', async () => {
        stubFetch({ body: { data: { ok: true }, errors: [] } });
        await expect(new HttpGraphQLFetcher('/graphql').query('{ ok }')).resolves.toEqual({ ok: true });
    });

    it('rejects a non-2xx response with a plain Error naming the status, without reading the body', async () => {
        const fetchMock = stubFetch({ ok: false, status: 500, statusText: 'Internal Server Error', body: undefined });

        const error = await new HttpGraphQLFetcher('/graphql').query('{ ok }').catch((e: unknown) => e);

        expect(fetchMock).toHaveBeenCalledTimes(1);
        expect(error).toBeInstanceOf(Error);
        expect(error).not.toBeInstanceOf(GraphQLRequestError);
        expect((error as Error).message).toBe('GraphQL request failed: 500 Internal Server Error');
    });

    it('rejects a 401 the same way as any other non-2xx status', async () => {
        stubFetch({ ok: false, status: 401, statusText: 'Unauthorized' });

        const error = await new HttpGraphQLFetcher('/graphql').query('{ ok }').catch((e: unknown) => e);

        expect(error).toBeInstanceOf(Error);
        expect(error).not.toBeInstanceOf(GraphQLRequestError);
        expect((error as Error).name).toBe('Error');
        expect((error as Error).message).toBe('GraphQL request failed: 401 Unauthorized');
    });

    it('resolves undefined when the answer has neither data nor errors', async () => {
        stubFetch({ body: {} });
        await expect(new HttpGraphQLFetcher('/graphql').query('{ ok }')).resolves.toBeUndefined();
    });
});

describe('useFetcher', () => {
    it('throws outside a FetcherProvider', () => {
        const spy = vi.spyOn(console, 'error').mockImplementation(() => {});
        expect(() => renderHook(() => useFetcher())).toThrow(/FetcherProvider/);
        spy.mockRestore();
    });
});
