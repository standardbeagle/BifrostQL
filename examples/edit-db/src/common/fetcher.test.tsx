import { describe, it, expect, vi, afterEach } from 'vitest';
import { renderHook } from '@testing-library/react';
import { createElement, type ReactNode } from 'react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { BifrostAuthError, BifrostGraphQLError } from '@bifrostql/react';
import {
    HttpGraphQLFetcher,
    GraphQLRequestError,
    FetcherProvider,
    EditorDataProvider,
    fetcherTransport,
    useFetcher,
    type GraphQLFetcher,
} from './fetcher';

// Pins the editor's built-in HTTP fetcher: what it sends, what it resolves with,
// and how each failure reaches the caller (message text, error type, `errors`,
// partial `data`). The data layer's move onto @bifrostql/react changes some of
// these on purpose; each change shows up here as an edited expectation:
// - empty variables are left out of the body (were sent as `{}`);
// - a non-2xx status reads `BifrostQL request failed: HTTP <status> <text>`
//   (was `GraphQL request failed: <status> <text>`);
// - a 401 is react's `BifrostAuthError` (was a plain `Error`);
// - an answer with neither data nor errors rejects (resolved `undefined`).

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

    it('leaves an empty variables object out of the body', async () => {
        const fetchMock = stubFetch({ body: { data: { ok: true } } });
        await new HttpGraphQLFetcher('/graphql').query('{ ok }', {});
        expect(sentBody(fetchMock)).toEqual({ query: '{ ok }' });
    });

    it('sends the headers the data layer hands it', async () => {
        const fetchMock = stubFetch({ body: { data: { ok: true } } });
        await new HttpGraphQLFetcher('/graphql').query('{ ok }', undefined, { headers: { 'Idempotency-Key': 'k-1' } });
        expect((fetchMock.mock.calls[0][1].headers as Record<string, string>)['Idempotency-Key']).toBe('k-1');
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
        expect(error).toBeInstanceOf(BifrostGraphQLError);
        expect(error).toBeInstanceOf(Error);
        const gql = error as GraphQLRequestError;
        expect(gql.code).toBe('CONFLICT');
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
        expect((error as Error).message).toBe('BifrostQL request failed: HTTP 500 Internal Server Error');
    });

    it('rejects a 401 with BifrostAuthError', async () => {
        stubFetch({ ok: false, status: 401, statusText: 'Unauthorized' });

        const error = await new HttpGraphQLFetcher('/graphql').query('{ ok }').catch((e: unknown) => e);

        expect(error).toBeInstanceOf(BifrostAuthError);
        expect(error).not.toBeInstanceOf(GraphQLRequestError);
        expect((error as Error).message).toBe('BifrostQL request failed: HTTP 401 Unauthorized');
    });

    it('rejects an answer with neither data nor errors', async () => {
        stubFetch({ body: {} });
        await expect(new HttpGraphQLFetcher('/graphql').query('{ ok }')).rejects.toThrow(
            'BifrostQL answer had no data and no errors',
        );
    });
});

function wrapperFor(provider: (children: ReactNode) => ReactNode) {
    const queryClient = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    return ({ children }: { children: ReactNode }) =>
        createElement(QueryClientProvider, { client: queryClient }, provider(children));
}

describe('fetcherTransport', () => {
    it('hands the fetcher the query, variables, signal and headers and answers with its data', async () => {
        const query = vi.fn(async () => ({ ok: true }));
        const controller = new AbortController();
        const answer = await fetcherTransport({ query } as unknown as GraphQLFetcher)({
            query: '{ ok }',
            variables: { id: '9007199254740993' },
            headers: { 'Idempotency-Key': 'k' },
            signal: controller.signal,
        });
        expect(answer).toEqual({ data: { ok: true } });
        expect(query).toHaveBeenCalledWith('{ ok }', { id: '9007199254740993' }, { signal: controller.signal, headers: { 'Idempotency-Key': 'k' } });
    });

    it("answers with the errors of a rejection that carries them (the desktop UI's string errors too)", async () => {
        const rejection = Object.assign(new Error('a; b'), {
            name: 'GraphQLRequestError',
            errors: ['a', { message: 'b', extensions: { code: 'CONFLICT' } }],
            data: { partial: 1 },
        });
        const fetcher: GraphQLFetcher = { query: async () => Promise.reject(rejection) };
        const answer = await fetcherTransport(fetcher)({ query: '{ ok }', variables: {}, headers: {} });
        expect(answer).toEqual({
            data: { partial: 1 },
            errors: [{ message: 'a' }, { message: 'b', extensions: { code: 'CONFLICT' } }],
        });
    });

    it('rethrows a rejection with no errors (a failure with no answer) unchanged', async () => {
        const failure = new Error('socket closed');
        const fetcher: GraphQLFetcher = { query: async () => Promise.reject(failure) };
        await expect(fetcherTransport(fetcher)({ query: '{ ok }', variables: {}, headers: {} })).rejects.toBe(failure);
    });
});

describe('useFetcher', () => {
    it('goes through the host fetcher and passes the abort signal', async () => {
        const query = vi.fn(async () => ({ ok: true }));
        const wrapper = wrapperFor((children) => createElement(FetcherProvider, { value: { query } as unknown as GraphQLFetcher }, children));
        const { result } = renderHook(() => useFetcher(), { wrapper });
        const controller = new AbortController();

        await expect(result.current.query('{ ok }', { a: 1 }, { signal: controller.signal })).resolves.toEqual({ ok: true });

        expect(query).toHaveBeenCalledTimes(1);
        const [text, variables, options] = query.mock.calls[0] as unknown as [string, unknown, { signal?: AbortSignal }];
        expect(text).toBe('{ ok }');
        expect(variables).toEqual({ a: 1 });
        expect(options.signal).toBe(controller.signal);
    });

    it('throws a GraphQL errors answer from the host fetcher as GraphQLRequestError with code and data', async () => {
        const fetcher: GraphQLFetcher = {
            query: async () =>
                Promise.reject(Object.assign(new Error('denied'), { errors: [{ message: 'denied', extensions: { code: 'ACCESS_DENIED' } }], data: { x: null } })),
        };
        const wrapper = wrapperFor((children) => createElement(FetcherProvider, { value: fetcher }, children));
        const { result } = renderHook(() => useFetcher(), { wrapper });

        const error = await result.current.query('{ x }').catch((e: unknown) => e);

        expect(error).toBeInstanceOf(GraphQLRequestError);
        expect((error as GraphQLRequestError).message).toBe('denied');
        expect((error as GraphQLRequestError).code).toBe('ACCESS_DENIED');
        expect((error as GraphQLRequestError).data).toEqual({ x: null });
    });

    it('over a uri POSTs to it and throws its errors answer as GraphQLRequestError', async () => {
        const fetchMock = stubFetch({ body: { errors: [{ message: 'bad' }] } });
        const wrapper = wrapperFor((children) => createElement(EditorDataProvider, { uri: '/gql' }, children));
        const { result } = renderHook(() => useFetcher(), { wrapper });

        const error = await result.current.query('{ x }').catch((e: unknown) => e);

        expect(fetchMock.mock.calls[0][0]).toBe('/gql');
        expect(error).toBeInstanceOf(GraphQLRequestError);
    });

    it('throws outside a FetcherProvider', () => {
        const spy = vi.spyOn(console, 'error').mockImplementation(() => {});
        expect(() => renderHook(() => useFetcher())).toThrow(/FetcherProvider/);
        spy.mockRestore();
    });
});
