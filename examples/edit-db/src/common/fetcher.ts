import { createContext, createElement, useContext, useMemo, type ReactElement, type ReactNode } from 'react';
import {
    BifrostContext,
    BifrostGraphQLError,
    BifrostProvider,
    BifrostValidationError,
    executeGraphQL,
    useBifrostClient,
    type BifrostConfig,
    type BifrostTransport,
    type GraphQLErrorEntry,
} from '@bifrostql/react';

/**
 * One entry of a GraphQL answer's `errors` list: `@bifrostql/react`'s
 * `GraphQLErrorEntry` (`extensions.code` typed as a string).
 */
export type GraphQLError = GraphQLErrorEntry;

/**
 * The server answered with GraphQL `errors`. A `BifrostGraphQLError` from
 * `@bifrostql/react` (so `code`, `fieldErrors` and `data` are there too) that
 * keeps the editor's own name, so both `instanceof GraphQLRequestError` and
 * `instanceof BifrostGraphQLError` hold. The message joins every error's
 * message with `; `; `data` is the partial result, when the server sent one.
 */
export class GraphQLRequestError extends BifrostGraphQLError {
    constructor(errors: readonly GraphQLError[], data?: unknown) {
        super(errors, data);
        this.name = 'GraphQLRequestError';
    }
}

export interface GraphQLQueryOptions {
    /** Abort signal — react-query passes one per query so superseded requests
     *  (rapid paging/filtering/navigation) can cancel in-flight fetches. */
    signal?: AbortSignal;
    /**
     * Headers the editor's data layer (`@bifrostql/react`) adds to this
     * request: a write's `Idempotency-Key`, and `Content-Type`. A fetcher over
     * HTTP should send them; one over another wire carries the ones it has
     * room for.
     */
    headers?: Record<string, string>;
}

export interface GraphQLFetcher {
    query<T = unknown>(query: string, variables?: Record<string, unknown>, options?: GraphQLQueryOptions): Promise<T>;
}

/** A GraphQL answer's error as the editor throws it: react's error, renamed. */
function toEditorError(error: unknown): unknown {
    if (
        error instanceof BifrostGraphQLError &&
        !(error instanceof GraphQLRequestError) &&
        !(error instanceof BifrostValidationError)
    ) {
        return new GraphQLRequestError(error.errors, error.data);
    }
    return error;
}

/**
 * POSTs `{ query, variables }` as JSON to `uri` through `@bifrostql/react`'s
 * client. Resolves with `data`; a GraphQL `errors` answer rejects with
 * {@link GraphQLRequestError}, a 401 with react's `BifrostAuthError`, any other
 * non-2xx status with an `Error` reading `BifrostQL request failed: HTTP
 * <status> <text>`, and an answer with neither `data` nor `errors` with an
 * `Error`.
 */
export class HttpGraphQLFetcher implements GraphQLFetcher {
    constructor(private readonly uri: string) {}

    async query<T = unknown>(query: string, variables?: Record<string, unknown>, options?: GraphQLQueryOptions): Promise<T> {
        try {
            return await executeGraphQL<T>(this.uri, options?.headers ?? {}, query, variables, options?.signal);
        } catch (error) {
            throw toEditorError(error);
        }
    }
}

/**
 * A host's {@link GraphQLFetcher} as `@bifrostql/react`'s transport. A rejection
 * carrying a GraphQL `errors` list (a {@link GraphQLRequestError}, or any error
 * with `errors` entries) is the server's answer; any other rejection is a
 * failure with no answer, passed through unchanged.
 */
export function fetcherTransport(fetcher: GraphQLFetcher): BifrostTransport {
    return async ({ query, variables, headers, signal }) => {
        try {
            const data = await fetcher.query(query, variables, { signal, headers });
            return { data };
        } catch (error) {
            const errors = (error as { errors?: unknown })?.errors;
            if (Array.isArray(errors) && errors.length > 0) {
                return {
                    data: (error as { data?: unknown }).data ?? undefined,
                    errors: errors.map((entry) =>
                        typeof entry === 'string' ? { message: entry } : (entry as GraphQLError),
                    ),
                };
            }
            throw error;
        }
    };
}

/** The cache scope of a provider fed by a host fetcher (it has no endpoint URL). */
export const FETCHER_CACHE_SCOPE = 'edit-db';

// Set by every editor data provider, so useFetcher can name the provider it needs.
const EditorDataContext = createContext(false);

type EditorDataProviderProps = { children?: ReactNode } & ({ uri: string; fetcher?: undefined } | { fetcher: GraphQLFetcher; uri?: undefined });

/**
 * The editor's data layer: a `BifrostProvider` over `uri` (react's own HTTP
 * client) or over a host fetcher (as its transport). Uses the surrounding
 * `QueryClient`.
 */
export function EditorDataProvider({ uri, fetcher, children }: EditorDataProviderProps): ReactElement {
    const config = useMemo<BifrostConfig>(
        () =>
            fetcher
                ? { endpoint: '', transport: fetcherTransport(fetcher), cacheScope: FETCHER_CACHE_SCOPE }
                : { endpoint: uri as string },
        [uri, fetcher],
    );
    return createElement(BifrostProvider, {
        config,
        children: createElement(EditorDataContext.Provider, { value: true }, children),
    });
}

/** Feeds the editor's data layer from a host fetcher (see {@link EditorDataProvider}). */
export function FetcherProvider({ value, children }: { value: GraphQLFetcher; children?: ReactNode }): ReactElement {
    return createElement(EditorDataProvider, { fetcher: value }, children);
}

/**
 * The editor's GraphQL client: `@bifrostql/react`'s `useBifrostClient().query`,
 * with a GraphQL `errors` answer thrown as {@link GraphQLRequestError}.
 */
export function useFetcher(): GraphQLFetcher {
    const inEditor = useContext(EditorDataContext);
    const config = useContext(BifrostContext);
    if (!inEditor || !config) throw new Error('useFetcher must be used within a FetcherProvider');
    const client = useBifrostClient();
    return useMemo<GraphQLFetcher>(
        () => ({
            query: <T,>(query: string, variables?: Record<string, unknown>, options?: GraphQLQueryOptions) =>
                client.query<T>(query, variables, { signal: options?.signal }).catch((error: unknown) => {
                    throw toEditorError(error);
                }),
        }),
        [client],
    );
}
