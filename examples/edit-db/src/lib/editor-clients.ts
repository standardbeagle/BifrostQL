/**
 * @module lib/editor-clients
 *
 * The query clients of the editors on one page. An `Editor` and a
 * `FormRunnerHost` each keep their own cache, and a write refreshed only the
 * cache it was made through: a grid open beside a form showed the old rows
 * until they went stale five minutes later. A write in one now marks the rows
 * of the others stale.
 */

import { useEffect, useState } from 'react';
import { MutationCache, QueryClient } from '@tanstack/react-query';
import { invalidateBifrostQueries } from '@bifrostql/react';

const mounted = new Set<QueryClient>();

/** One mounted editor's or form's query client, joined with the others on the page. */
export function useEditorQueryClient(): QueryClient {
    const [client] = useState(createClient);
    useEffect(() => {
        mounted.add(client);
        return () => { mounted.delete(client); };
    }, [client]);
    return client;
}

/**
 * Tell every editor and form on the page that rows changed outside it, for
 * example by a SQL statement the host ran. The ones on screen read again.
 */
export function notifyRowsChanged(): void {
    markStale(null);
}

function createClient(): QueryClient {
    const client: QueryClient = new QueryClient({
        defaultOptions: { queries: { staleTime: 5 * 60 * 1000, retry: 1 } },
        // The write refreshes its own cache through its hook; this is for the rest.
        mutationCache: new MutationCache({ onSuccess: () => markStale(client) }),
    });
    return client;
}

function markStale(writer: QueryClient | null): void {
    for (const client of mounted) {
        if (client === writer) continue;
        const scopes = new Set(client.getQueryCache().getAll()
            .filter((query) => query.queryKey[0] === 'bifrost')
            .map((query) => query.queryKey[1] as string));
        // Any table name reaches every row entry of the scope; schema reads are kept.
        for (const scope of scopes) invalidateBifrostQueries(client, scope, ['rows']);
    }
}
